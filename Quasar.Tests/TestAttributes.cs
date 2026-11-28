using Xunit;

namespace Quasar.Tests;

/// <summary>
/// Runs a test only on Linux. Other platforms report it as skipped rather than
/// silently passed.
/// </summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "This test requires Linux.";
    }
}

/// <summary>
/// Runs a test only on Windows. Other platforms report it as skipped rather than
/// silently passed.
/// </summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "This test requires Windows.";
    }
}

/// <summary>
/// Runs a test only on Linux with a <c>python3</c> interpreter on the PATH, for tests that run one of the Python
/// scripts Quasar ships. Elsewhere it is reported as skipped rather than silently passed.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class LinuxPythonFactAttribute : FactAttribute
{
    public LinuxPythonFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "This test requires Linux.";
        else if (!OnPath("python3"))
            Skip = "This test requires a python3 interpreter on the PATH.";
    }

    private static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(folder => File.Exists(Path.Combine(folder, program)));
}

/// <summary>
/// Runs a theory only on Linux. Other platforms report it as skipped rather than
/// silently passed.
/// </summary>
public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "This test requires Linux.";
    }
}
