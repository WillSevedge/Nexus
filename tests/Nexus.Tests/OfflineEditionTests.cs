using System.Text.RegularExpressions;

namespace Nexus.Tests;

/// <summary>
/// The offline edition has no AI connector, no MCP server and no way to reach the network. These checks scan the
/// source of everything that ships (the hub and the add-ins), so a change that brings any of it back fails the build.
/// </summary>
public sealed class OfflineEditionTests
{
    private static readonly string Src = Path.Combine(RepoRoot(), "src");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Nexus.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Nexus.sln not found above the test folder.");
    }

    private static IEnumerable<(string File, int Line, string Text)> SourceLines(params string[] extensions)
    {
        foreach (var file in Directory.EnumerateFiles(Src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(Src, file).Replace('\\', '/');
            if (rel.Contains("/bin/") || rel.Contains("/obj/") || !extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
            int n = 0;
            foreach (var line in File.ReadLines(file))
            {
                n++;
                yield return (rel, n, line);
            }
        }
    }

    [Fact]
    public void Nothing_ships_an_AI_connector_or_an_MCP_server()
    {
        var found = SourceLines(".cs", ".xaml", ".csproj")
            .Where(l => Regex.IsMatch(l.Text, @"\b(Claude|Anthropic|OpenAI|ChatGPT|Copilot|MCP|Mcp|LLM)\b"))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}").ToList();
        Assert.True(found.Count == 0, "AI or MCP references in the shipped source:\n" + string.Join("\n", found));
        Assert.False(File.Exists(Path.Combine(Src, "Nexus.Mcp", "Nexus.Mcp.csproj")), "The MCP server project is back.");
    }

    [Fact]
    public void Nothing_ships_a_way_to_reach_the_network()
    {
        // Network and web APIs. XML namespace strings ("http://schemas…") are names, not connections, so only code that
        // opens connections is looked for.
        var pattern = new Regex(@"\b(HttpClient|HttpWebRequest|WebRequest|WebClient|HttpListener|TcpClient|TcpListener|UdpClient|Socket|SslStream|" +
                                @"System\.Net\.Http|System\.Net\.Sockets|System\.Net\.WebSockets|WebSocket|SmtpClient|FtpWebRequest|Dns\.)\b");
        var found = SourceLines(".cs").Where(l => pattern.IsMatch(l.Text)).Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}").ToList();
        Assert.True(found.Count == 0, "Network code in the shipped source:\n" + string.Join("\n", found));

        // Nothing opens a web address either.
        var links = SourceLines(".cs", ".xaml").Where(l => Regex.IsMatch(l.Text, @"Process\.Start[^;]*https?://|NavigateUri=|<Hyperlink\b|RequestNavigate"))
            .Select(l => $"{l.File}:{l.Line}: {l.Text.Trim()}").ToList();
        Assert.True(links.Count == 0, "Web links in the shipped source:\n" + string.Join("\n", links));
    }

    [Fact]
    public void Every_pipe_refuses_connections_from_other_computers()
    {
        string compat = File.ReadAllText(Path.Combine(Src, "Nexus.Agent.Shared", "Compat.cs"));
        string hub = File.ReadAllText(Path.Combine(Src, "Nexus.Hub", "HubInstance.cs"));
        Assert.Contains("WellKnownSidType.NetworkSid", compat);
        Assert.Contains("WellKnownSidType.NetworkSid", hub);
        var servers = SourceLines(".cs").Where(l => l.Text.Contains("new NamedPipeServerStream(") || l.Text.Contains("NamedPipeServerStreamAcl.Create("))
            .Select(l => l.File).Distinct().OrderBy(f => f).ToList();
        Assert.Equal(new[] { "Nexus.Agent.Shared/Compat.cs", "Nexus.Hub/HubInstance.cs" }, servers);
    }

    [Fact]
    public void The_hub_never_unpacks_itself_into_the_temp_folder()
    {
        // WPF's native DLLs ship beside Nexus.exe: unpacked into %TEMP% they vanish when Windows cleans it, and some PCs
        // block running files from there.
        string project = File.ReadAllText(Path.Combine(Src, "Nexus.Hub", "Nexus.Hub.csproj"));
        Assert.Contains("<IncludeNativeLibrariesForSelfExtract>false</IncludeNativeLibrariesForSelfExtract>", project);
        string publish = File.ReadAllText(Path.Combine(RepoRoot(), "build", "Publish-Hub.cmd"));
        Assert.DoesNotContain("IncludeNativeLibrariesForSelfExtract=true", publish);
    }
}
