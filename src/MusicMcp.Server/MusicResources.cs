using System.ComponentModel;
using System.Text.Json;
using MusicMcp.Application;
using ModelContextProtocol.Server;

namespace MusicMcp.Server;

[McpServerResourceType]
public sealed class MusicResources(ProjectAgentService Projects, ProjectWorkspace Workspace)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    [McpServerResource(UriTemplate = "musicmcp://server/info", Name = "MusicMCP server information", MimeType = "application/json")]
    [Description("Describes the local workspace boundary and MCP conventions.")]
    public string GetServerInfo() => JsonSerializer.Serialize(new
    {
        WorkspaceRoot = Workspace.Root,
        PathPolicy = "Tool paths are relative to WorkspaceRoot and cannot escape it.",
        RevisionPolicy = "Every mutation and render start requires the exact current composition revision.",
    }, JsonOptions);

    [McpServerResource(UriTemplate = "musicmcp://project/{ProjectPath}/summary", Name = "MusicMCP project summary", MimeType = "application/json")]
    [Description("Reads a bounded project summary. Encode directory separators in ProjectPath when constructing the URI.")]
    public string GetProjectSummary(string ProjectPath) => JsonSerializer.Serialize(Projects.Inspect(Uri.UnescapeDataString(ProjectPath), MaximumEvents: 0), JsonOptions);
}
