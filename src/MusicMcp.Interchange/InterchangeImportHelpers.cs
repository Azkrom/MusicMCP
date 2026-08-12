using System.Xml;
using System.Xml.Linq;

namespace MusicMcp.Interchange;

internal static class InterchangeImportHelpers
{
    public const long MaximumXmlBytes = 16 * 1024 * 1024;
    public const int MaximumTracks = 256;
    public const int MaximumNotes = 1_000_000;

    public static XDocument LoadXml(Stream Stream, long MaximumBytes)
    {
        if (Stream.CanSeek && Stream.Length > MaximumBytes)
        {
            throw new InvalidDataException($"Interchange XML exceeds the {MaximumBytes}-byte limit.");
        }

        var Settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaximumBytes,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        using var Reader = XmlReader.Create(Stream, Settings);
        return XDocument.Load(Reader, LoadOptions.None);
    }

    public static string SafeId(string Prefix, string? Value, int Index)
    {
        var Source = string.IsNullOrWhiteSpace(Value) ? $"{Index + 1}" : Value;
        var Safe = string.Concat(Source.Select(Character => char.IsLetterOrDigit(Character) || Character is '.' or '-' or '_' ? Character : '_'));
        return $"{Prefix}.{Safe}";
    }
}
