using System;
using System.IO;

namespace PickCanvas
{
    internal static class BuildIdentity
    {
#if PICKCANVAS_DEVELOPMENT
        internal static bool Development => true;
        internal static string Channel => "development";
#else
        internal static bool Development => false;
        internal static string Channel => "production";
#endif
        internal static string MainMutexName =>
            OperatingSystem.IsWindows()
                ? (Development ? @"Local\PickCanvas.Windows.Development.Main" : @"Local\PickCanvas.Windows.Main")
                : (
                    Development
                        ? @"Global\PickCanvas.CrossPlatform.Development.Main"
                        : @"Global\PickCanvas.CrossPlatform.Main"
                );

        internal static string DefaultProfile() =>
            OperatingSystem.IsMacOS()
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Library",
                    "Application Support",
                    Development ? "local.personal.PickCanvas.Development" : "local.personal.PickCanvas.REA"
                )
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PickCanvas",
                    Development ? "Development" : "Windows"
                );
    }
}
