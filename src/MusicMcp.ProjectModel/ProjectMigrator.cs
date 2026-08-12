using System.Text.Json;
using System.Text.Json.Nodes;

namespace MusicMcp.ProjectModel;

public interface IProjectMigration
{
    string FromVersion { get; }

    string ToVersion { get; }

    JsonObject Migrate(JsonObject Project);
}

public sealed class ProjectMigrator
{
    public const string CurrentVersion = "0.6.0";

    private static readonly IReadOnlySet<string> DirectlySupportedVersions = new HashSet<string>(StringComparer.Ordinal) { "0.1.0", "0.2.0", "0.3.0", "0.4.0", "0.5.0", CurrentVersion };

    private readonly IReadOnlyDictionary<string, IProjectMigration> Migrations;

    public ProjectMigrator(IEnumerable<IProjectMigration> Migrations)
    {
        this.Migrations = Migrations.ToDictionary(Item => Item.FromVersion, StringComparer.Ordinal);
    }

    public byte[] Migrate(ReadOnlySpan<byte> Utf8Json)
    {
        var Root = JsonNode.Parse(Utf8Json) as JsonObject
            ?? throw new JsonException("The project root must be a JSON object.");
        var Version = Root["SchemaVersion"]?.GetValue<string>()
            ?? throw new JsonException("SchemaVersion is required.");
        if (DirectlySupportedVersions.Contains(Version))
        {
            return Utf8Json.ToArray();
        }

        var Visited = new HashSet<string>(StringComparer.Ordinal);
        while (Version != CurrentVersion)
        {
            if (!Visited.Add(Version) || !Migrations.TryGetValue(Version, out var Migration))
            {
                throw new JsonException($"No safe migration path exists from project schema '{Version}' to '{CurrentVersion}'.");
            }

            Root = Migration.Migrate(Root.DeepClone().AsObject());
            Version = Root["SchemaVersion"]?.GetValue<string>()
                ?? throw new JsonException($"Migration from '{Migration.FromVersion}' did not write SchemaVersion.");
            if (Version != Migration.ToVersion)
            {
                throw new JsonException($"Migration from '{Migration.FromVersion}' declared '{Migration.ToVersion}' but produced '{Version}'.");
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(Root);
    }
}
