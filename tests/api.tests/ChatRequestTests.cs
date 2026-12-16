using Xunit;

namespace ApiTests;

public class ChatRequestTests
{
    private static ChatTurn User(string content = "What did he build?") => new("user", content);
    private static ChatTurn Assistant(string content = "He built things.") => new("assistant", content);

    private static string? Validate(params ChatTurn[] turns) => new ChatRequest([.. turns]).Validate();

    // ---------- Size ----------

    [Fact]
    public void TheLargestValidRequest_FitsUnderTheBodySizeCap_EvenWhenEveryCharacterIsEscaped()
    {
        // System.Text.Json writes non-ASCII characters as six-byte \uXXXX escapes, the worst case for the byte count.
        var turns = Enumerable.Range(0, ChatRequest.MaxMessages)
            .Select(i => i % 2 == 0
                ? Assistant(new string('é', ChatRequest.MaxAssistantLength))
                : User(new string('é', ChatRequest.MaxContentLength)))
            .Append(User(new string('é', ChatRequest.MaxContentLength)))
            .Take(ChatRequest.MaxMessages)
            .ToList();
        Assert.Null(new ChatRequest(turns).Validate());

        var bytes = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(new { messages = turns }));

        Assert.True(bytes < ChatRequest.MaxBodyBytes, $"{bytes} bytes would be rejected by the {ChatRequest.MaxBodyBytes}-byte cap");
    }

    // ---------- Accepted ----------

    [Fact]
    public void SingleUserMessage_IsValid()
    {
        Assert.Null(Validate(User()));
    }

    [Fact]
    public void AlternatingConversationEndingWithUser_IsValid()
    {
        Assert.Null(Validate(User("q1"), Assistant("a1"), User("q2")));
    }

    [Fact]
    public void ExactlyMaxMessages_IsValid()
    {
        var turns = Enumerable.Range(0, ChatRequest.MaxMessages)
            .Select(i => i % 2 == 0 ? Assistant() : User()) // 12 messages: assistant first, user last
            .ToArray();

        Assert.Null(Validate(turns));
    }

    // ---------- Message list ----------

    [Fact]
    public void NullMessages_IsRejected()
    {
        Assert.Equal("messages is required.", new ChatRequest(null).Validate());
    }

    [Fact]
    public void EmptyMessages_IsRejected()
    {
        Assert.Equal("messages is required.", Validate());
    }

    [Fact]
    public void OneMoreThanMax_IsRejected()
    {
        var turns = Enumerable.Range(0, ChatRequest.MaxMessages + 1).Select(_ => User()).ToArray();

        Assert.Equal($"At most {ChatRequest.MaxMessages} messages are allowed.", Validate(turns));
    }

    [Fact]
    public void NullElement_IsRejected()
    {
        var request = new ChatRequest([User(), null!]);

        Assert.Equal("Messages must not be null.", request.Validate());
    }

    // ---------- Roles ----------

    [Theory]
    [InlineData("system")]
    [InlineData("tool")]
    [InlineData("User")]       // roles are case-sensitive
    [InlineData("ASSISTANT")]
    [InlineData("")]
    [InlineData(" user")]
    public void UnknownRole_IsRejected(string role)
    {
        Assert.Equal("Role must be 'user' or 'assistant'.", Validate(new ChatTurn(role, "hi"), User()));
    }

    [Fact]
    public void NullRole_IsRejected()
    {
        Assert.Equal("Role must be 'user' or 'assistant'.", Validate(new ChatTurn(null!, "hi"), User()));
    }

    // ---------- Content ----------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public void BlankContent_IsRejected(string content)
    {
        Assert.Equal("Message content must not be empty.", Validate(User(content)));
    }

    [Fact]
    public void NullContent_IsRejected()
    {
        Assert.Equal("Message content must not be empty.", Validate(new ChatTurn("user", null!)));
    }

    [Fact]
    public void UserMessage_AtTheLimit_IsValid_AndOneOverIsRejected()
    {
        Assert.Null(Validate(User(new string('x', ChatRequest.MaxContentLength))));
        Assert.Equal(
            $"Messages are limited to {ChatRequest.MaxContentLength} characters.",
            Validate(User(new string('x', ChatRequest.MaxContentLength + 1))));
    }

    [Fact]
    public void AssistantMessage_HasALargerLimitThanUserMessages()
    {
        // Earlier answers are sent back as history and can be much longer than a question.
        var longAnswer = new string('x', ChatRequest.MaxContentLength + 1);

        Assert.Null(Validate(Assistant(longAnswer), User()));
        Assert.Null(Validate(Assistant(new string('x', ChatRequest.MaxAssistantLength)), User()));
        Assert.Equal(
            $"Messages are limited to {ChatRequest.MaxAssistantLength} characters.",
            Validate(Assistant(new string('x', ChatRequest.MaxAssistantLength + 1)), User()));
    }

    [Fact]
    public void ContentIsNotTrimmedBeforeTheLengthCheck()
    {
        var padded = new string(' ', ChatRequest.MaxContentLength) + "x";

        Assert.Contains("limited to", Validate(User(padded)));
    }

    // ---------- Last message ----------

    [Fact]
    public void LastMessageMustBeFromTheUser()
    {
        Assert.Equal("The last message must be from the user.", Validate(User(), Assistant()));
    }

    // ---------- Which problem is reported first ----------

    [Fact]
    public void ListProblemsComeBeforePerMessageProblems()
    {
        var turns = Enumerable.Range(0, ChatRequest.MaxMessages + 1).Select(_ => new ChatTurn("system", "")).ToArray();

        Assert.StartsWith("At most", Validate(turns));
    }

    [Fact]
    public void RoleIsCheckedBeforeContent()
    {
        Assert.Equal("Role must be 'user' or 'assistant'.", Validate(new ChatTurn("system", ""), User()));
    }

    [Fact]
    public void EarliestBadMessageIsReported()
    {
        Assert.Equal("Message content must not be empty.", Validate(User(""), new ChatTurn("system", "x"), User()));
    }
}
