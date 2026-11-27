using System;
using System.Collections.Generic;

namespace ColdTurkeyRemovalUtility.Core.Common;

public static class Constants
{
    public const string AppName = "Cold Turkey Removal Utility";
    public const string LogFileName = "ColdTurkeyRemoval.log";
    public const string LogFolder = "ColdTurkeyRemovalUtility";

    public static readonly string[] KnownBinaryNames = new[]
    {
        "Cold Turkey Blocker.exe",
        "CTServiceInstaller.exe",
        "CTHostInstaller.exe",
        "CTMsgHostChrome.exe",
        "CTMsgHostEdge.exe",
        "CTMsgHostFirefox.exe",
        "ServiceHub.Helper.exe",
        "ServiceHub.Power.exe",
        "unins000.exe"
    };

    public static readonly string[] KnownProcessNames = new[]
    {
        "Cold Turkey Blocker",
        "CTServiceInstaller",
        "CTHostInstaller",
        "CTMsgHostChrome",
        "CTMsgHostEdge",
        "CTMsgHostFirefox",
        "ServiceHub.Helper",
        "ServiceHub.Power"
    };

    public static readonly string[] KnownExtensionIdsChrome = new[]
    {
        "pganeibhckoanndahmnfggfoeofncnii",
        "efnolkfmdbinpkbnfigocgfglnhahldj"
    };

    public static readonly string[] KnownExtensionIdsEdge = new[]
    {
        "jfphahkinplobmabmgjmjgflbhjjddeb"
    };

    public static readonly string[] KnownExtensionIdsFirefox = new[]
    {
        "coldturkey@getcoldturkey.com"
    };

    public const string NativeMessagingHostName = "com.coldturkey.coldturkey";

    public static readonly string[] CommonInstallationDirectories = new[]
    {
        @"C:\Program Files\Cold Turkey",
        @"C:\Program Files (x86)\Cold Turkey"
    };

    public static readonly string[] CommonDataDirectories = new[]
    {
        @"C:\ProgramData\Cold Turkey"
    };

    // System directories that must NEVER be flagged as a Cold Turkey install folder or touched for folder deletion
    public static readonly string[] ProtectedSystemDirectories = new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
    };
}
