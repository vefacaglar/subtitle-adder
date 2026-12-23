namespace SubtitleAdder.Core;

/// <summary>
/// Where the app keeps its data (profiles, settings, providers, media index, video cache):
/// <c>%LOCALAPPDATA%\SubtitleAdder</c>, or the folder named by <c>SUBTITLE_ADDER_DATA_DIR</c>. The tests set the variable,
/// so that they never open the profile database of whoever runs them. Read once, when the first store is created.
/// </summary>
public static class AppDataFolder
{
    public const string OverrideVariable = "SUBTITLE_ADDER_DATA_DIR";

    public static string Root { get; } = Resolve(Environment.GetEnvironmentVariable(OverrideVariable));

    internal static string Resolve(string? overridden) => string.IsNullOrWhiteSpace(overridden)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleAdder")
        : Path.GetFullPath(overridden.Trim());
}
