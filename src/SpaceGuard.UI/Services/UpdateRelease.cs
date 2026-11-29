namespace SpaceGuard.UI.Services;

public sealed record UpdateRelease(
    string Version,
    string ReleaseNotes,
    string DownloadUrl,
    string ChecksumUrl);
