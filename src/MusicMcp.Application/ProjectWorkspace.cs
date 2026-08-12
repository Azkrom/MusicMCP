using MusicMcp.IO;

namespace MusicMcp.Application;

public sealed class ProjectWorkspace
{
    private readonly WorkspaceFileSystem FileSystem;

    public ProjectWorkspace(string RootPath) => FileSystem = new WorkspaceFileSystem(RootPath);

    public string Root => FileSystem.Root;

    public string ResolveFile(string RelativePath, bool MustExist = true)
    {
        return MustExist ? FileSystem.ResolveExistingFile(RelativePath) : FileSystem.ResolveNewFile(RelativePath);
    }

    public string ResolveDirectory(string RelativePath, bool MustExist = false)
    {
        return FileSystem.ResolveDirectory(RelativePath, MustExist);
    }

    public string GetRelativePath(string FullPath) => FileSystem.GetRelativePath(FullPath);

    public void RevalidateExistingFile(string FullPath) => FileSystem.RevalidateExistingFile(FullPath);

    public void RevalidateNewFile(string FullPath) => FileSystem.RevalidateNewFile(FullPath);
}
