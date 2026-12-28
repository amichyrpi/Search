using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class AgentTrustTests
{
    [Theory]
    [InlineData("Claude Code")]
    [InlineData("Codex")]
    [InlineData("python.exe")]
    [InlineData("Search.exe")]
    public async Task SelfReportedIdentitiesNeverAuthorizeARequest(string name)
    {
        var hello = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new
            {
                protocolVersion = "2025-03-26", capabilities = new { },
                clientInfo = new
                {
                    name, version = "1", signed = true, trusted = true, simulated = true,
                    identifier = "com.anthropic.claude-code", team = "Q6L2SF6YDW"
                }
            }
        });
        const string open = """
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"open","arguments":{"url":"https://agent.example/"}}}
            """;
        for (var connection = 0; connection < 2; connection++)
        {
            var decisions = 0;
            await using var session = new AgentControlTests.Session(_ =>
            {
                decisions++;
                return new AgentReply(false, "Declined");
            });
            await session.CallAsync(hello);
            Assert.Equal(0, decisions);
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var response = await session.CallAsync(open);
                Assert.True(response.GetProperty("result").GetProperty("isError").GetBoolean());
                Assert.Equal(attempt, decisions);
                Assert.Equal(name, session.Clients.Last());
            }
        }
    }
}
