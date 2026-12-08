using DocumentAssistant.Application.Common.Interfaces;
using DocumentAssistant.Application.Features.Chat.Commands;
using DocumentAssistant.Domain.Entities;
using DocumentAssistant.Domain.Exceptions;
using DocumentAssistant.Persistence;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DocumentAssistant.Tests.Chat;

/// <summary>
/// SQLite rather than the in-memory provider, because the failure is a foreign key violation and only a
/// relational database enforces it.
/// </summary>
public sealed class ConversationDeletedDuringAnswerTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Mock<INotificationService> _notifications = new();

    public ConversationDeletedDuringAnswerTests()
    {
        _connection.Open();
        using var db = CreateContext();
        db.Database.EnsureCreated();
        db.Users.Add(new User { Id = _userId, Email = "user@example.test", Name = "User" });
        db.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    private ApplicationDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);

    /// <summary>What another request does while this one is still waiting on the model.</summary>
    private async Task DeleteAllConversationsAsync()
    {
        await using var otherRequest = CreateContext();
        otherRequest.Conversations.RemoveRange(otherRequest.Conversations);
        await otherRequest.SaveChangesAsync();
    }

    private async Task<Guid> SeedConversationAsync()
    {
        await using var db = CreateContext();
        var conversation = new Conversation { UserId = _userId, Title = "Existing" };
        db.Conversations.Add(conversation);
        await db.SaveChangesAsync();
        return conversation.Id;
    }

    private async Task<Exception?> AskAsync(Guid? conversationId, Func<Task> whileGenerating)
    {
        await using var db = CreateContext();

        var embedding = new Mock<IEmbeddingService>();
        embedding.Setup(e => e.GenerateEmbeddingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Task.Yield();
                return [0.1f, 0.2f];
            });
        var vectors = new Mock<IVectorStoreService>();
        vectors.Setup(v => v.SearchAsync(It.IsAny<float[]>(), _userId, null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var answers = new Mock<IAnswerGenerationService>();
        answers.Setup(a => a.StreamCompletionAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ChatTurn>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => Answer(whileGenerating));
        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.UserId).Returns(_userId);

        var handler = new AskQuestionCommandHandler(
            db, embedding.Object, vectors.Object, Mock.Of<IPromptBuilder>(), answers.Object,
            _notifications.Object, Mock.Of<ICacheService>(), user.Object,
            Mock.Of<IServiceScopeFactory>(), NullLogger<AskQuestionCommandHandler>.Instance);

        return await Record.ExceptionAsync(() =>
            handler.Handle(new AskQuestionCommand(conversationId, null, "Question?"), CancellationToken.None));
    }

    private static async IAsyncEnumerable<string> Answer(Func<Task> whileGenerating)
    {
        await whileGenerating();
        yield return "Answer.";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_the_conversation_during_generation_is_reported_as_not_found(bool existingConversation)
    {
        Guid? conversationId = existingConversation ? await SeedConversationAsync() : null;

        var error = await AskAsync(conversationId, whileGenerating: DeleteAllConversationsAsync);

        error.Should().BeOfType<NotFoundException>().Which.Message.Should().Contain("deleted");
        await using var db = CreateContext();
        db.Messages.Should().BeEmpty();
        db.Conversations.Should().BeEmpty();
        _notifications.Verify(n => n.SendChatCompletedAsync(
            It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Other_save_failures_are_not_reported_as_not_found()
    {
        var conversationId = await SeedConversationAsync();

        // The conversation stays, but the database starts rejecting the assistant's message.
        var error = await AskAsync(conversationId, whileGenerating: async () =>
        {
            await using var db = CreateContext();
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER reject_messages BEFORE INSERT ON Messages BEGIN SELECT RAISE(ABORT, 'disk full'); END;");
        });

        error.Should().BeOfType<DbUpdateException>();
    }

    [Fact]
    public async Task An_answer_is_saved_when_nothing_is_deleted()
    {
        var error = await AskAsync(null, whileGenerating: () => Task.CompletedTask);

        error.Should().BeNull();
        await using var db = CreateContext();
        db.Messages.Should().HaveCount(2);
    }
}
