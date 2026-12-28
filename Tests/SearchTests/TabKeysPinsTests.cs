using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TabKeysPinsTests
{
    [Theory]
    [InlineData("{}", TabKeyPins.All)]
    [InlineData("""{"tabs.keysLeaveOutPins":false}""", TabKeyPins.All)]
    [InlineData("""{"tabs.keysLeaveOutPins":true}""", TabKeyPins.None)]
    [InlineData("""{"tabs.keysLeaveOutPins":true,"tabs.keysPins":"squares"}""", TabKeyPins.Squares)]
    [InlineData("""{"tabs.keysPins":"all","tabs.keysLeaveOutPins":true}""", TabKeyPins.All)]
    public void LegacyPreferenceYieldsToTheExplicitChoiceAfterRestart(string json, TabKeyPins expected)
    {
        var prefs = JsonSerializer.Deserialize<Preferences>(json)!;
        Assert.Equal(expected, prefs.TabKeyPins);
        prefs.TabKeyPins = TabKeyPins.Squares;
        var saved = JsonSerializer.Serialize(prefs);
        Assert.DoesNotContain("tabs.keysLeaveOutPins", saved);
        Assert.DoesNotContain("tabs.keysPins", saved);
        Assert.Equal(TabKeyPins.Squares, JsonSerializer.Deserialize<Preferences>(saved)!.TabKeyPins);
    }

    [Fact]
    public void NumberingAndCyclingPassOverTheSamePins()
    {
        var prefs = new Preferences { ListPins = true };
        var browser = new Browser(new WindowSession(), prefs);
        browser.Restore();
        var first = browser.Active!;
        first.SetPin(true);
        var second = browser.Open();
        second.SetPin(true, true);
        var third = browser.Open();
        third.SetPin(true, true, Guid.NewGuid());
        var a = browser.Open();
        var b = browser.Open();
        var c = browser.Open();
        Tab[] Counted()
        {
            var numbered = browser.NumberedTabs();
            Assert.Equal(browser.TabKeyOrder().Where(prefs.CountsForTabKeys), numbered.Select(target => target.Page));
            Assert.All(numbered, target => Assert.Equal(target.Id, target.Page.Id));
            return numbered.Select(target => target.Page).ToArray();
        }
        Assert.Equal([first, second, third, a, b, c], Counted());
        prefs.TabKeyPins = TabKeyPins.Squares;
        Assert.Equal([first, a, b, c], Counted());
        browser.Select(first);
        Assert.Same(a, browser.StepTab(1));
        browser.Select(third);
        Assert.Same(first, browser.StepTab(-1));
        browser.Select(first);
        Assert.Same(c, browser.StepTab(-1));
        prefs.ListPins = false;
        Assert.Equal([first, second, third, a, b, c], Counted());
        prefs.ListPins = true;
        prefs.TabKeyPins = TabKeyPins.None;
        Assert.Equal([a, b, c], Counted());
        browser.Select(a);
        Assert.Same(b, browser.StepTab(1));
        browser.Select(c);
        Assert.Same(a, browser.StepTab(1));
        browser.Select(a);
        Assert.Same(c, browser.StepTab(-1));
        browser.Select(second);
        Assert.Same(a, browser.StepTab(1));
        browser.Select(first);
        Assert.Same(c, browser.StepTab(-1));
    }
}
