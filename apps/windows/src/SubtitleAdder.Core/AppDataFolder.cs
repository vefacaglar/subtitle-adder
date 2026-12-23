using System.Security.Cryptography;
using System.Text;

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

    /// <summary>
    /// What separates instances on another data folder from the user's own app, or null for the normal folder: they get
    /// pipes and a mutex of their own, so a test run never exchanges state or files with the app that is open.
    /// </summary>
    public static string? InstanceScope { get; } = ScopeOf(Environment.GetEnvironmentVariable(OverrideVariable));

    internal static string? ScopeOf(string? overridden) => string.IsNullOrWhiteSpace(overridden)
        ? null
        : "data-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Resolve(overridden)).ToUpperInvariant())))[..16];

    internal static string Resolve(string? overridden) => string.IsNullOrWhiteSpace(overridden)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleAdder")
        : Path.GetFullPath(overridden.Trim());
}
