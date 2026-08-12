using MusicMcp.Compiler;
using MusicMcp.Domain;

namespace MusicMcp.Interchange;

public sealed record InterchangeLoss(
    string Code,
    string Disposition,
    string Scope,
    string Message,
    int AffectedCount);

public sealed record InterchangeArtifact(
    string Format,
    string FormatVersion,
    int TrackCount,
    int NoteCount,
    int AudioClipCount,
    IReadOnlyList<string> IncludedFiles,
    IReadOnlyList<InterchangeLoss> Losses);

public sealed record InterchangeFormatCapability(
    string Format,
    string Extension,
    string Version,
    IReadOnlyList<string> Preserves,
    IReadOnlyList<string> KnownLimits);

public sealed record InterchangeCapabilities(IReadOnlyList<InterchangeFormatCapability> Formats);

public sealed record InterchangeImportInspection(
    string Format,
    string FormatVersion,
    string SourceSha256,
    string Title,
    int TrackCount,
    int NoteCount,
    int AudioClipCount,
    IReadOnlyList<InterchangeLoss> Losses);

public sealed record ImportedInterchangeProject(
    ProjectDocument Project,
    InterchangeImportInspection Inspection);

public sealed class InterchangeExporter(MusicXmlExporter MusicXml, DawProjectExporter DawProject)
{
    public InterchangeArtifact Export(ProjectDocument Project, RenderPlan Plan, string ProjectRoot, string Format, string OutputPath)
    {
        return Format switch
        {
            "MusicXml" => MusicXml.Export(Project, Plan, OutputPath),
            "DawProject" => DawProject.Export(Project, Plan, ProjectRoot, OutputPath),
            _ => throw new ArgumentException("Format must be MusicXml or DawProject.", nameof(Format)),
        };
    }

    public static InterchangeCapabilities GetCapabilities() => new([
        new InterchangeFormatCapability(
            "MusicXml",
            ".musicxml",
            "4.0",
            ["Track names", "Pitched notes", "Exact tick timing", "Polyphonic voices", "Measure-crossing ties", "Tempo", "Meter", "Velocity", "Selected articulations", "Section/marker labels"],
            ["Audio clips", "Mixer graph", "Effects", "Automation", "Instrument backend state", "Pattern identity", "Semantic drum names"]),
        new InterchangeFormatCapability(
            "DawProject",
            ".dawproject",
            "1.0",
            ["Note tracks", "Audio clips and media", "Tempo/meter automation", "Volume/pan automation", "Buses", "Sends", "Markers", "Section boundaries"],
            ["Renderer-specific instruments", "MusicMCP built-in effects", "Logical articulations", "Reusable pattern identity", "Audio-clip gain"]),
    ]);
}

public sealed class InterchangeImporter(MusicXmlImporter MusicXml, DawProjectImporter DawProject)
{
    public InterchangeImportInspection Inspect(string Format, string SourcePath) => Format switch
    {
        "MusicXml" => MusicXml.Import(SourcePath).Inspection,
        "DawProject" => DawProject.Import(SourcePath).Inspection,
        _ => throw new ArgumentException("Format must be MusicXml or DawProject.", nameof(Format)),
    };

    public ImportedInterchangeProject Import(string Format, string SourcePath) => Format switch
    {
        "MusicXml" => MusicXml.Import(SourcePath),
        "DawProject" => DawProject.Import(SourcePath),
        _ => throw new ArgumentException("Format must be MusicXml or DawProject.", nameof(Format)),
    };
}

internal sealed class LossCollector
{
    private readonly Dictionary<(string Code, string Disposition, string Scope, string Message), int> Items = [];

    public void Add(string Code, string Disposition, string Scope, string Message, int Count = 1)
    {
        if (Count <= 0)
        {
            return;
        }

        var Key = (Code, Disposition, Scope, Message);
        Items[Key] = Items.GetValueOrDefault(Key) + Count;
    }

    public IReadOnlyList<InterchangeLoss> ToArray() => Items
        .OrderBy(Item => Item.Key.Code, StringComparer.Ordinal)
        .ThenBy(Item => Item.Key.Scope, StringComparer.Ordinal)
        .Select(Item => new InterchangeLoss(Item.Key.Code, Item.Key.Disposition, Item.Key.Scope, Item.Key.Message, Item.Value))
        .ToArray();
}
