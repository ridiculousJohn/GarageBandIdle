using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace RidiculousGaming.GarageBandIdle.Editor
{
    // The Development Build flag and the C# variant are independent in Unity 6.7.
    // Section 12.14.5 requires both boot checks in development and neither in release.
    internal sealed class BootValidationBuildCheck : IPreprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            var summary = report.summary;
            var target = NamedBuildTarget.FromBuildTargetGroup(summary.platformGroup);
            var development = (summary.options & BuildOptions.Development) != 0;
            // Script Debugging selects the Debug variant for this build.
            var variant = (summary.options & BuildOptions.AllowDebugging) != 0
                ? ManagedCodeVariant.Debug
                : PlayerSettings.GetManagedCodeVariant(target);
            var checks = variant == ManagedCodeVariant.Checked || variant == ManagedCodeVariant.Debug;
            if (development == checks)
                return;

            var required = development ? "Checked or Debug" : "Release or Instrumented";
            throw new BuildFailedException(
                $"{summary.platform}: Development Build is {development} and Managed Code Variant is {variant}. " +
                $"Set Managed Code Variant to {required} in the active profile's Player Settings " +
                "so boot validation is compiled only for development builds.");
        }
    }
}
