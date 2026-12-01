using System.IO;
using System.Threading;

namespace SpaceGuard.Core.Safety;

/// <summary>Filesystem abstraction used by <see cref="PathGuard"/> and <see cref="SafeDeleter"/>.</summary>
public interface IPathSystem
{
    string? ResolveFinalPath(string path);
    bool IsReparsePoint(string path);
    bool PathExists(string path);
    bool FileExists(string path);
    bool DirectoryExists(string path);
    DriveType GetDriveType(string driveRoot);
    long GetFileSize(string path);
    bool IsFileInUse(string path);
    long ComputeDirectorySizeSafe(string path, CancellationToken cancellationToken = default);
}
