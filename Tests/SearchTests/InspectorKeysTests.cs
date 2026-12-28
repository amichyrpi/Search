using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class InspectorKeysTests
{
    [Theory]
    [InlineData(0.5, -1, 0.5)]
    [InlineData(0.67, -1, 0.5)]
    [InlineData(1.0, 1, 1.1)]
    [InlineData(1.22, 1, 1.5)]
    [InlineData(2.5, 0, 1.0)]
    [InlineData(3, 1, 3)]
    [InlineData(double.NaN, -1, 0.9)]
    public void InspectorZoomUsesReleaseLevels(double scale, int step, double expected) =>
        Assert.Equal(expected, InspectorLayout.Zoomed(scale, step));

    [Fact]
    public void SnippetsKeepNamesAndTextOnlyInTheirOwningLibrary()
    {
        var first = new Library { InspectorSnippets = new() };
        var snippets = first.InspectorSnippets;
        var one = snippets.Create();
        var two = snippets.Create();
        Assert.Equal("Script snippet #1", one.Name);
        Assert.Equal("Script snippet #2", two.Name);
        Assert.False(snippets.Rename(two, "  "));
        Assert.False(snippets.Rename(two, " Script snippet #1 "));
        Assert.True(snippets.Rename(one, "   Arithmetic   "));
        one.Text = "21 * 2";
        Assert.Equal("Script snippet #1", snippets.Create().Name);
        snippets.Items.Remove(two);
        Assert.False(snippets.Rename(two, "Removed"));
        var restored = System.Text.Json.JsonSerializer.Deserialize<Library>(
            System.Text.Json.JsonSerializer.Serialize(first))!.InspectorSnippets!;
        Assert.Equal("21 * 2", restored.Items.Single(item => item.Name == "Arithmetic").Text);
        Assert.Equal(2, restored.Items.Count);
        Assert.Null(new Library().InspectorSnippets);
    }

    [Theory]
    [InlineData(true, 'F', true, false, false, InspectorFind.Field)]
    [InlineData(true, 'G', true, false, false, InspectorFind.Next)]
    [InlineData(true, 'G', true, true, false, InspectorFind.Previous)]
    [InlineData(false, 'F', true, false, false, InspectorFind.None)]
    [InlineData(true, 'F', true, true, false, InspectorFind.None)]
    [InlineData(true, 'F', false, false, false, InspectorFind.None)]
    [InlineData(true, 'F', true, false, true, InspectorFind.None)]
    [InlineData(true, 'I', true, false, true, InspectorFind.None)]
    public void OnlyTheFocusedInspectorTakesFindKeys(bool focused, char key, bool ctrl, bool shift, bool alt, InspectorFind expected) =>
        Assert.Equal(expected, InspectorKeys.Find(focused, key, ctrl, shift, alt));
}
