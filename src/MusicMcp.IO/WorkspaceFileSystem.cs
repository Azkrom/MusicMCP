namespace MusicMcp.IO;

public sealed class WorkspaceFileSystem
{
    private readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public WorkspaceFileSystem(string RootPath)
    {
        var FullRoot = Path.GetFullPath(RootPath);
        Root = string.Equals(FullRoot, Path.GetPathRoot(FullRoot), PathComparison)
            ? FullRoot
            : FullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(Root))
        {
            Directory.CreateDirectory(Root);
        }

        RejectReparsePoint(new DirectoryInfo(Root), "The configured workspace root itself cannot be a symbolic link, junction, or other reparse point.");
    }

    public string Root { get; }

    public string ResolveExistingFile(string RelativePath)
    {
        var FullPath = ResolveLexical(RelativePath);
        ValidateExistingSegments(FullPath);
        if (!File.Exists(FullPath))
        {
            throw new FileNotFoundException($"Workspace file '{RelativePath}' does not exist.", FullPath);
        }

        RejectReparsePoint(new FileInfo(FullPath), "Workspace files cannot be symbolic links or reparse points.");
        return FullPath;
    }

    public string ResolveNewFile(string RelativePath)
    {
        var FullPath = ResolveLexical(RelativePath);
        ValidateExistingSegments(FullPath);
        if (File.Exists(FullPath))
        {
            RejectReparsePoint(new FileInfo(FullPath), "Workspace files cannot be symbolic links or reparse points.");
        }

        return FullPath;
    }

    public string ResolveDirectory(string RelativePath, bool MustExist = false)
    {
        var FullPath = ResolveLexical(RelativePath);
        ValidateExistingSegments(FullPath);
        if (MustExist && !Directory.Exists(FullPath))
        {
            throw new DirectoryNotFoundException($"Workspace directory '{RelativePath}' does not exist.");
        }

        return FullPath;
    }

    public void RevalidateExistingFile(string FullPath)
    {
        var RelativePath = GetRelativePath(FullPath);
        _ = ResolveExistingFile(RelativePath);
    }

    public void RevalidateNewFile(string FullPath)
    {
        var RelativePath = GetRelativePath(FullPath);
        _ = ResolveNewFile(RelativePath);
    }

    public string GetRelativePath(string FullPath)
    {
        var CanonicalPath = Path.GetFullPath(FullPath);
        EnsureContained(CanonicalPath);
        return Path.GetRelativePath(Root, CanonicalPath).Replace('\\', '/');
    }

    private string ResolveLexical(string RelativePath)
    {
        if (string.IsNullOrWhiteSpace(RelativePath) || Path.IsPathRooted(RelativePath))
        {
            throw new ArgumentException("A non-empty path relative to the configured workspace root is required.", nameof(RelativePath));
        }

        ValidateRelativeSyntax(RelativePath);

        var FullPath = Path.GetFullPath(Path.Combine(Root, RelativePath));
        EnsureContained(FullPath);
        return FullPath;
    }

    private static void ValidateRelativeSyntax(string RelativePath)
    {
        if (RelativePath.Contains('\0'))
        {
            throw new ArgumentException("Workspace paths cannot contain null characters.", nameof(RelativePath));
        }

        var Segments = RelativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (Segments.Any(Item => Item is "." or ".."))
        {
            throw new UnauthorizedAccessException("Workspace paths cannot contain traversal segments.");
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var Segment in Segments)
        {
            if (Segment.Contains(':') || Segment.EndsWith(' ') || Segment.EndsWith('.'))
            {
                throw new UnauthorizedAccessException("Workspace paths cannot contain alternate data streams or ambiguous Windows path segments.");
            }

            var DeviceName = Segment.Split('.')[0].ToUpperInvariant();
            if (DeviceName is "CON" or "PRN" or "AUX" or "NUL" ||
                DeviceName.Length == 4 && (DeviceName.StartsWith("COM", StringComparison.Ordinal) || DeviceName.StartsWith("LPT", StringComparison.Ordinal)) && DeviceName[3] is >= '1' and <= '9')
            {
                throw new UnauthorizedAccessException("Workspace paths cannot use reserved Windows device names.");
            }
        }
    }

    private void ValidateExistingSegments(string FullPath)
    {
        EnsureContained(FullPath);
        var Relative = Path.GetRelativePath(Root, FullPath);
        var Current = Root;
        foreach (var Segment in Relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            Current = Path.Combine(Current, Segment);
            if (Directory.Exists(Current))
            {
                RejectReparsePoint(new DirectoryInfo(Current), $"Workspace path segment '{GetRelativePath(Current)}' is a symbolic link, junction, or reparse point.");
                continue;
            }

            if (File.Exists(Current))
            {
                RejectReparsePoint(new FileInfo(Current), $"Workspace path segment '{GetRelativePath(Current)}' is a symbolic link or reparse point.");
            }

            break;
        }
    }

    private void EnsureContained(string FullPath)
    {
        var Prefix = Root.EndsWith(Path.DirectorySeparatorChar) || Root.EndsWith(Path.AltDirectorySeparatorChar)
            ? Root
            : Root + Path.DirectorySeparatorChar;
        if (!FullPath.StartsWith(Prefix, PathComparison) && !string.Equals(FullPath, Root, PathComparison))
        {
            throw new UnauthorizedAccessException("The requested path escapes the configured workspace root.");
        }
    }

    private static void RejectReparsePoint(FileSystemInfo Info, string Message)
    {
        Info.Refresh();
        if (Info.Exists && (Info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException(Message);
        }
    }
}
