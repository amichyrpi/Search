using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class AgentQuestionPlaceTests
{
    [Fact]
    public void NamedPlaceIsDisclosedWithoutPromisingAccessToIt()
    {
        var detail = AgentQuestion.Detail("Terminal", "Work");
        Assert.Contains("Terminal", detail);
        Assert.Contains("It asked to work in Work.", detail);
        Assert.DoesNotContain("didn't say", detail);
        Assert.Contains("separate, temporary InPrivate profile", detail);
    }

    [Fact]
    public void NoPlaceIsSaidPlainlyAndDoesNotMeanTheUsersProfile()
    {
        var detail = AgentQuestion.Detail("", null);
        Assert.StartsWith("It didn't say where to work.", detail);
        Assert.Contains("cannot access your tabs or sign-ins", detail);
        Assert.Contains("needs your approval", detail);
    }
}
