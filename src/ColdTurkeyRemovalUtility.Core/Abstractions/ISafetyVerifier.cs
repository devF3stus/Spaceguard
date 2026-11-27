using ColdTurkeyRemovalUtility.Core.Models;

namespace ColdTurkeyRemovalUtility.Core.Abstractions;

public interface ISafetyVerifier
{
    VerifiedComponent VerifyInstallationDirectory(string path, ISystemOperations ops);
    VerifiedComponent VerifyProgramDataDirectory(string path, ISystemOperations ops);
    VerifiedComponent VerifyProcess(ProcessInfo proc, IReadOnlyList<string> verifiedInstallDirs);
    VerifiedComponent VerifyService(ServiceInfo service, IReadOnlyList<string> verifiedInstallDirs);
    VerifiedComponent VerifyScheduledTask(TaskInfo task, IReadOnlyList<string> verifiedInstallDirs);
    VerifiedComponent VerifyRunEntry(RegistryRunEntry runEntry, IReadOnlyList<string> verifiedInstallDirs);
    VerifiedComponent VerifyNativeHost(NativeHostEntry host, IReadOnlyList<string> verifiedInstallDirs);
    VerifiedComponent VerifyBrowserExtension(ExtensionInfo ext);
    VerifiedComponent VerifyStartMenuShortcut(string shortcutPath, IReadOnlyList<string> verifiedInstallDirs);
}
