using DocumentAssistant.Infrastructure.Caching;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using StackExchange.Redis;

namespace DocumentAssistant.Tests.Caching;

public class RedisCacheServiceTests
{
    private const string SecretDetail = "secret-host.example:6379,password=hunter2";

    private readonly Mock<IDatabase> _database = new();
    private readonly Mock<IConnectionMultiplexer> _multiplexer = new();
    private readonly ManualTimeProvider _time = new();
    private readonly RecordingLogger<RedisCacheService> _logger = new();

    public RedisCacheServiceTests()
    {
        _multiplexer.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(() => _database.Object);
    }

    private RedisCacheService CreateService() =>
        new(new Lazy<IConnectionMultiplexer>(() => _multiplexer.Object), _logger, _time);

    private void FailEveryCommandWith(Exception exception) =>
        _database.DefaultValueProvider = new FailingCommands(exception);

    private void ReturnOnGet(RedisValue value) =>
        _database.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).ReturnsAsync(value);

    private int CommandCount => _database.Invocations.Count;

    public static TheoryData<Exception> Outages => new()
    {
        new RedisTimeoutException(SecretDetail, CommandStatus.Sent),
        new RedisConnectionException(ConnectionFailureType.UnableToConnect, SecretDetail)
    };

    [Fact]
    public async Task Get_returns_the_cached_value()
    {
        ReturnOnGet("[1.5,2.5]");

        var result = await CreateService().GetAsync<float[]>("emb:1");

        result.Should().Equal(1.5f, 2.5f);
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Get_returns_default_on_a_cache_miss()
    {
        ReturnOnGet(RedisValue.Null);

        var result = await CreateService().GetAsync<string>("missing");

        result.Should().BeNull();
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Set_writes_the_serialized_value()
    {
        await CreateService().SetAsync("chat:1", "hello", TimeSpan.FromHours(1));

        var write = _database.Invocations.Should().ContainSingle().Subject;
        write.Method.Name.Should().Be(nameof(IDatabase.StringSetAsync));
        write.Arguments[0].ToString().Should().Be("chat:1");
        write.Arguments[1].ToString().Should().Be("\"hello\"");
    }

    [Fact]
    public async Task Remove_deletes_the_key()
    {
        await CreateService().RemoveAsync("chat:1");

        var delete = _database.Invocations.Should().ContainSingle().Subject;
        delete.Method.Name.Should().Be(nameof(IDatabase.KeyDeleteAsync));
        delete.Arguments[0].ToString().Should().Be("chat:1");
    }

    [Theory]
    [MemberData(nameof(Outages))]
    public async Task Every_operation_survives_a_timeout_or_connection_failure(Exception outage)
    {
        FailEveryCommandWith(outage);

        // A fresh service each time, so the pause after one failure does not skip the next command.
        (await CreateService().GetAsync<string>("k")).Should().BeNull();
        await CreateService().SetAsync("k", "v", TimeSpan.FromMinutes(1));
        await CreateService().RemoveAsync("k");

        CommandCount.Should().Be(3);
    }

    [Theory]
    [MemberData(nameof(Outages))]
    public async Task Remove_by_prefix_survives_an_outage(Exception outage)
    {
        _multiplexer.Setup(m => m.GetEndPoints(It.IsAny<bool>())).Throws(outage);

        await CreateService().RemoveByPrefixAsync("chat:");
    }

    [Theory]
    [MemberData(nameof(Outages))]
    public async Task Redis_is_left_alone_for_a_while_after_an_outage(Exception outage)
    {
        FailEveryCommandWith(outage);
        var service = CreateService();

        await service.GetAsync<string>("k");
        await service.SetAsync("k", "v", TimeSpan.FromMinutes(1));
        await service.GetAsync<string>("k");
        CommandCount.Should().Be(1);

        _time.Advance(RedisCacheService.RetryDelay);
        await service.GetAsync<string>("k");
        CommandCount.Should().Be(2);
    }

    [Fact]
    public async Task An_error_reply_does_not_pause_the_cache()
    {
        FailEveryCommandWith(new RedisServerException("ERR max requests limit exceeded"));
        var service = CreateService();

        await service.GetAsync<string>("k");
        await service.GetAsync<string>("k");

        CommandCount.Should().Be(2);
    }

    [Fact]
    public async Task Repeated_failures_are_logged_once_per_interval_without_sensitive_detail()
    {
        FailEveryCommandWith(new RedisConnectionException(ConnectionFailureType.UnableToConnect, SecretDetail));
        var service = CreateService();

        for (var i = 0; i < 5; i++)
        {
            await service.GetAsync<string>("chat:user-id:hash");
            _time.Advance(RedisCacheService.RetryDelay);
        }

        var entry = _logger.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Message.Should().Contain("UnableToConnect")
            .And.NotContain("secret-host").And.NotContain("hunter2").And.NotContain("user-id");
        entry.Exception.Should().BeNull();

        _time.Advance(RedisCacheService.WarningInterval);
        await service.GetAsync<string>("k");
        _logger.Entries.Should().HaveCount(2);
    }

    [Fact]
    public async Task Caching_resumes_and_says_so_when_Redis_comes_back()
    {
        FailEveryCommandWith(new RedisTimeoutException(SecretDetail, CommandStatus.Sent));
        var service = CreateService();
        await service.GetAsync<string>("k");

        ReturnOnGet("\"back\"");
        _time.Advance(RedisCacheService.RetryDelay);

        (await service.GetAsync<string>("k")).Should().Be("back");
        _logger.Entries.Last().Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    public async Task A_corrupt_entry_is_treated_as_a_miss()
    {
        ReturnOnGet("{not json");

        (await CreateService().GetAsync<float[]>("emb:1")).Should().BeNull();
    }

    [Fact]
    public async Task Unrelated_errors_are_not_swallowed()
    {
        FailEveryCommandWith(new InvalidOperationException("bug"));

        var act = () => CreateService().GetAsync<string>("k");

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_value_that_cannot_be_serialized_still_throws()
    {
        var cyclic = new Node();
        cyclic.Next = cyclic;

        var act = () => CreateService().SetAsync("k", cyclic, TimeSpan.FromMinutes(1));

        await act.Should().ThrowAsync<System.Text.Json.JsonException>();
    }

    private sealed class Node
    {
        public Node? Next { get; set; }
    }
}
