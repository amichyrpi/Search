using System.Text;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class WorkerPrivacyTests
{
    [Theory]
    [InlineData("", "const first = navigator.globalPrivacyControl;")]
    [InlineData("'use strict';", "const value = 42;")]
    [InlineData("\uFEFF", "const π = 3.14;")]
    [InlineData("#!/usr/bin/env node\n", "self.onconnect = handler;")]
    [InlineData("// header\n'use strict'", "\n!function(){}();")]
    [InlineData("/*🍀*/ 'other'; 'use strict'", " /*\n*/ const x = 1;")]
    [InlineData("'use strict' /* comment */ ;", "\r\nimport './script.js';")]
    [InlineData("'escaped\\'string';\r\n\"use strict\";", "\nconst Object = 5;")]
    [InlineData("", "'message'\n.toUpperCase();")]
    [InlineData("", "'test'\n + something;")]
    [InlineData("", "'test'\n instanceof String;")]
    public void InstallsAfterDirectivesWithoutChangingSourceBytes(string prologue, string rest)
    {
        foreach (var enabled in new[] { false, true })
        {
            var script = Encoding.UTF8.GetBytes(prologue + rest);
            var expected = Encoding.UTF8.GetBytes(prologue + ";try{" + WorkerPrivacy.Install(enabled) + "}catch{};" + rest);
            Assert.Equal(expected, WorkerPrivacy.WithSignal(script, enabled));
        }
    }

    [Fact]
    public void MalformedUtf8InCommentDoesNotShiftTheInsertionPoint()
    {
        byte[] prefix = [.. "/*"u8, 0xff, 0xe2, 0x82, .. "*/ 'use strict';"u8];
        var rest = "const initial = navigator.globalPrivacyControl;"u8;
        var worker = WorkerPrivacy.WithSignal([.. prefix, .. rest], true);
        Assert.True(worker.AsSpan().StartsWith(prefix));
        Assert.True(worker.AsSpan(prefix.Length).StartsWith(";try{"u8));
        Assert.True(worker.AsSpan().EndsWith(rest));
    }

    [Theory]
    [InlineData("application/javascript; charset=utf-8", true)]
    [InlineData("Text/JavaScript", true)]
    [InlineData("application/ecmascript", true)]
    [InlineData("text/html; javascript=true", false)]
    [InlineData("application/javascript+json", false)]
    [InlineData("text/plain", false)]
    [InlineData(null, false)]
    public void RecognizesOnlyJavaScriptResponses(string? type, bool expected) =>
        Assert.Equal(expected, WorkerPrivacy.IsJavaScript(type));
}
