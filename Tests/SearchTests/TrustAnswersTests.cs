using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TrustAnswersTests
{
    private readonly TrustAnswers answers = new();
    private readonly Guid tab = Guid.NewGuid();
    private readonly DateTimeOffset now = DateTimeOffset.UnixEpoch;
    private readonly List<bool> replies = [];

    [Fact]
    public void OneQuestionForAllWaitingConnections()
    {
        Assert.True(answers.Join("a.example|aa", tab, replies.Add, now));
        Assert.False(answers.Join("a.example|aa", tab, replies.Add, now));
        Assert.False(answers.Join("a.example|aa", tab, replies.Add, now));
        Assert.Empty(replies);
        answers.Answer("a.example|aa", tab, false, now);
        Assert.Equal([false, false, false], replies);
    }

    [Fact]
    public void GoBackRefusesTheSiteForFiveSeconds()
    {
        Assert.True(answers.Join("a.example|1", tab, replies.Add, now));
        Assert.True(answers.Join("a.example|2", tab, replies.Add, now));
        answers.Answer("a.example|1", tab, false, now);
        Assert.Equal([false, false], replies);
        Assert.False(answers.Join("a.example|3", tab, replies.Add, now.AddSeconds(1)));
        Assert.Equal([false, false, false], replies);
        Assert.True(answers.Join("b.example|1", tab, replies.Add, now.AddSeconds(1)));
        Assert.True(answers.Join("a.example|1", tab, replies.Add, now.AddSeconds(5)));
    }

    [Fact]
    public void ContinueIsForTheExactCertificateOnly()
    {
        Assert.True(answers.Join("a.example|1", tab, replies.Add, now));
        Assert.False(answers.Join("a.example|1", tab, replies.Add, now));
        Assert.True(answers.Join("a.example|2", tab, replies.Add, now));
        answers.Answer("a.example|1", tab, true, now);
        Assert.Equal([true, true], replies);
        Assert.True(answers.Join("a.example|3", tab, replies.Add, now));
        Assert.False(answers.Join("a.example|1", tab, replies.Add, now.AddSeconds(1)));
        Assert.Equal([true, true, true], replies);
        Assert.True(answers.Join("a.example|1", tab, replies.Add, now.AddSeconds(5)));
    }

    [Fact]
    public void TabsNeverWaitOnEachOthersQuestions()
    {
        var other = Guid.NewGuid();
        Assert.True(answers.Join("a.example|1", tab, replies.Add, now));
        Assert.True(answers.Join("a.example|1", other, replies.Add, now));
        answers.Answer("a.example|1", other, true, now);
        Assert.Equal([true], replies);
        answers.Answer("a.example|1", tab, false, now);
        Assert.Equal([true, false], replies);
    }

    [Fact]
    public void AStaleAnswerCannotCallTwiceOrGrantAccess()
    {
        Assert.True(answers.Join("a.example|1", tab, replies.Add, now));
        Assert.False(answers.Join("a.example|1", tab, replies.Add, now));
        answers.Answer("a.example|1", tab, false, now);
        answers.Answer("a.example|1", tab, true, now.AddSeconds(6));
        Assert.Equal([false, false], replies);
        Assert.True(answers.Join("a.example|1", tab, replies.Add, now.AddSeconds(6)));
    }
}
