using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DocumentAssistant.API.HealthChecks;
using DocumentAssistant.Application.Common.Interfaces;
using DocumentAssistant.Application.Features.Chat.Commands;
using DocumentAssistant.Infrastructure;
using DocumentAssistant.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using StackExchange.Redis;

namespace DocumentAssistant.Tests.Caching;

/// <summary>The real client and DI registration pointed at a Redis that is not there.</summary>
public class RedisUnavailableTests
{
    private static ServiceProvider BuildProvider(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Redis:ConnectionString"] = connectionString })
            .Build();

        return new ServiceCollection().AddLogging().AddInfrastructure(configuration).BuildServiceProvider();
    }

    private static string DeadEndpoint()
    {
        // Bind then release a port, so nothing is listening on it.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return $"127.0.0.1:{port},connectTimeout=500";
    }

    public static TheoryData<string> BrokenConnectionStrings => new()
    {
        DeadEndpoint(),
        "no-such-host.invalid:6379,connectTimeout=500",
        // Even with abortConnect=true in the setting, startup and requests must not fail.
        DeadEndpoint() + ",abortConnect=true",
        "",
        "localhost:6379,notAnOption=1"
    };

    [Theory]
    [MemberData(nameof(BrokenConnectionStrings))]
    public async Task Cache_operations_do_not_throw(string connectionString)
    {
        await using var provider = BuildProvider(connectionString);
        var cache = provider.GetRequiredService<ICacheService>();

        (await cache.GetAsync<string>("k")).Should().BeNull();
        await cache.SetAsync("k", "v", TimeSpan.FromMinutes(1));
        await cache.RemoveAsync("k");
        await cache.RemoveByPrefixAsync("k");
    }

    [Fact]
    public async Task Commands_fail_fast_while_disconnected()
    {
        await using var provider = BuildProvider(DeadEndpoint());
        var cache = provider.GetRequiredService<ICacheService>();
        await cache.GetAsync<string>("warm-up"); // pays the one-off connect timeout

        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) await cache.GetAsync<string>("k");

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Health_check_reports_degraded_rather_than_unhealthy()
    {
        await using var provider = BuildProvider(DeadEndpoint());
        var check = new RedisHealthCheck(provider.GetRequiredService<Lazy<IConnectionMultiplexer>>());

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Exception.Should().BeNull();
    }

    [Fact]
    public async Task Chat_still_answers()
    {
        await using var provider = BuildProvider(DeadEndpoint());
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        var userId = Guid.NewGuid();
        var embedding = new Mock<IEmbeddingService>();
        embedding.Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([0.1f, 0.2f]);
        var vectors = new Mock<IVectorStoreService>();
        vectors.Setup(v => v.SearchAsync(It.IsAny<float[]>(), userId, null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var answers = new Mock<IAnswerGenerationService>();
        answers.Setup(a => a.StreamCompletionAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ChatTurn>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => Tokens("It ", "works."));
        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.UserId).Returns(userId);

        var handler = new AskQuestionCommandHandler(
            db, embedding.Object, vectors.Object, Mock.Of<IPromptBuilder>(), answers.Object,
            Mock.Of<INotificationService>(), provider.GetRequiredService<ICacheService>(), user.Object,
            Mock.Of<IServiceScopeFactory>(), NullLogger<AskQuestionCommandHandler>.Instance);

        var result = await handler.Handle(new AskQuestionCommand(null, null, "Does it work?"), CancellationToken.None);

        result.Answer.Should().Be("It works.");
        db.Messages.Should().HaveCount(2);
        embedding.Verify(e => e.GenerateEmbeddingAsync("Does it work?", It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async IAsyncEnumerable<string> Tokens(params string[] tokens)
    {
        foreach (var token in tokens)
        {
            await Task.Yield();
            yield return token;
        }
    }
}
