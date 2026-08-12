using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MusicMcp.Domain;

namespace MusicMcp.ProjectModel;

public sealed class ProjectLoader
{
    private static readonly JsonSerializerOptions CompactOptions = GetOptions(false);
    private static readonly JsonSerializerOptions IndentedOptions = GetOptions(true);
    private readonly ProjectMigrator Migrator;

    public ProjectLoader(IEnumerable<IProjectMigration>? Migrations = null)
    {
        Migrator = new ProjectMigrator(Migrations ?? []);
    }

    public ProjectDocument Load(string ProjectPath)
    {
        var Bytes = File.ReadAllBytes(ProjectPath);
        return Load(Bytes);
    }

    public ProjectDocument Load(ReadOnlySpan<byte> Utf8Json)
    {
        JsonDuplicateKeyValidator.Validate(Utf8Json);
        var MigratedJson = Migrator.Migrate(Utf8Json);
        var Project = JsonSerializer.Deserialize<ProjectDocument>(MigratedJson, CompactOptions);
        return Project ?? throw new JsonException("The project document is null.");
    }

    public string Format(ProjectDocument Project) => JsonSerializer.Serialize(Project, IndentedOptions) + Environment.NewLine;

    public string GetCompositionHash(ProjectDocument Project)
    {
        var Json = JsonSerializer.SerializeToUtf8Bytes(NormalizeForCompositionHash(Project), CompactOptions);
        using var Document = JsonDocument.Parse(Json);
        using var Stream = new MemoryStream();
        using (var Writer = new Utf8JsonWriter(Stream, new JsonWriterOptions { Indented = false }))
        {
            CanonicalJson.Write(Writer, Document.RootElement, string.Empty);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Stream.ToArray()));
    }

    private static ProjectDocument NormalizeForCompositionHash(ProjectDocument Project)
    {
        if (Project.SchemaVersion is not ("0.3.0" or "0.4.0" or "0.5.0" or "0.6.0"))
        {
            return Project;
        }

        return Project with
        {
            Patterns = Project.Patterns.Select(Pattern => Pattern with
            {
                NoteEvents = Pattern.NoteEvents.Select(Note => Note with { Articulation = Note.Articulation ?? "Default" }).ToArray(),
                DrumHits = Pattern.DrumHits.Select(Hit => Hit with { Articulation = Hit.Articulation ?? "Default" }).ToArray(),
            }).ToArray(),
        };
    }

    public static JsonSerializerOptions GetOptions(bool WriteIndented)
    {
        return new JsonSerializerOptions
        {
            AllowTrailingCommas = false,
            PropertyNameCaseInsensitive = false,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            WriteIndented = WriteIndented,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }
}

internal static class JsonDuplicateKeyValidator
{
    public static void Validate(ReadOnlySpan<byte> Utf8Json)
    {
        var Reader = new Utf8JsonReader(Utf8Json, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 128,
        });
        var Scopes = new Stack<HashSet<string>?>();

        while (Reader.Read())
        {
            switch (Reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    Scopes.Push(new HashSet<string>(StringComparer.Ordinal));
                    break;
                case JsonTokenType.StartArray:
                    Scopes.Push(null);
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    Scopes.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    var Scope = Scopes.Peek();
                    var Name = Reader.GetString() ?? string.Empty;
                    if (Scope is null || !Scope.Add(Name))
                    {
                        throw new JsonException($"Duplicate JSON property '{Name}' is not allowed.");
                    }

                    break;
            }
        }
    }
}

internal static class CanonicalJson
{
    private static readonly HashSet<string> ExcludedMetadataProperties = new(StringComparer.Ordinal)
    {
        "CreatedAtUtc",
        "ModifiedAtUtc",
    };

    public static void Write(Utf8JsonWriter Writer, JsonElement Element, string Path)
    {
        switch (Element.ValueKind)
        {
            case JsonValueKind.Object:
                Writer.WriteStartObject();
                foreach (var Property in Element.EnumerateObject().OrderBy(Item => Item.Name, StringComparer.Ordinal))
                {
                    if (Path == "/Metadata" && ExcludedMetadataProperties.Contains(Property.Name))
                    {
                        continue;
                    }

                    Writer.WritePropertyName(Property.Name);
                    Write(Writer, Property.Value, $"{Path}/{Property.Name}");
                }

                Writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                Writer.WriteStartArray();
                foreach (var Item in Element.EnumerateArray())
                {
                    Write(Writer, Item, Path);
                }

                Writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                Writer.WriteStringValue(Element.GetString());
                break;
            case JsonValueKind.Number:
                if (Element.TryGetInt64(out var Integer))
                {
                    Writer.WriteNumberValue(Integer);
                }
                else if (Element.TryGetDecimal(out var Decimal))
                {
                    Writer.WriteNumberValue(Decimal);
                }
                else
                {
                    Writer.WriteNumberValue(Element.GetDouble());
                }

                break;
            case JsonValueKind.True:
                Writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                Writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                Writer.WriteNullValue();
                break;
            default:
                throw new JsonException($"Unsupported JSON value kind {Element.ValueKind}.");
        }
    }
}
