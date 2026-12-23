namespace SubtitleAdder.Core;

/// <summary>The Windows registration itself (the app writes the registry; tests use a fake). Every call may block.</summary>
public interface IFileAssociations
{
    bool IsRegistered();

    /// <summary>Throws when the registration can't be written.</summary>
    void Register();

    /// <summary>Throws when the registration can't be removed.</summary>
    void Unregister();
}

/// <param name="IsRegistered">The state found afterwards, which is what the card should show.</param>
/// <param name="Error">Why the change failed, or null.</param>
public sealed record FileAssociationResult(bool IsRegistered, Exception? Error);

/// <summary>
/// The file-type registration and the user's opt-out from it. Everything runs off the caller's thread and one at a
/// time, in a fixed order: the user's choice is written to the settings file first, then the registry. So a quit right
/// after the click can't lose the opt-out, and an instance started meanwhile already reads it. The registration made
/// at launch gives way to the user: once Settings changed anything, it does nothing.
/// </summary>
public sealed class FileAssociationSwitch(IFileAssociations associations, ISettingsStore settings)
{
    public const string DisabledKey = "fileAssociationsDisabled";
    private const string ExeName = "SubtitleAdder.exe";

    private readonly Lock _gate = new();
    private bool _userActed;   // guarded by _gate

    /// <summary>
    /// Whether this process registers itself when it starts: only as SubtitleAdder.exe (not under `dotnet`), not after
    /// an opt-out, and not when it runs on another data folder (a test run must not take over the user's file types).
    /// </summary>
    public static bool ShouldRegisterOnLaunch(string? exePath, bool? disabled, string? dataFolderOverride) =>
        string.Equals(Path.GetFileName(exePath), ExeName, StringComparison.OrdinalIgnoreCase) &&
        disabled != true &&
        string.IsNullOrWhiteSpace(dataFolderOverride);

    /// <summary>The registration made at launch; false when it was skipped or failed (nobody waits for it).</summary>
    public Task<bool> RegisterOnLaunchAsync() => Task.Run(() =>
    {
        lock (_gate)
        {
            // Read again right before writing: another instance may have opted out since this one started.
            if (_userActed || settings.GetBool(DisabledKey) == true) return false;
            try
            {
                associations.Register();
                return true;
            }
            catch (Exception)
            {
                return false;   // registry access is restricted
            }
        }
    });

    public Task<bool> IsRegisteredAsync() => Task.Run(associations.IsRegistered);

    /// <summary>The user's choice in Settings. A failed change puts the stored choice back.</summary>
    /// <param name="onlyIfNeeded">Leaves an existing registration as it is.</param>
    public Task<FileAssociationResult> ApplyAsync(bool register, bool onlyIfNeeded = false) => Task.Run(() =>
    {
        lock (_gate)
        {
            _userActed = true;
            var previous = settings.GetBool(DisabledKey);
            Store(!register);
            Exception? failure = null;
            try
            {
                if (!register) associations.Unregister();
                else if (!onlyIfNeeded || !associations.IsRegistered()) associations.Register();
            }
            catch (Exception error)
            {
                failure = error;
                Store(previous);
            }
            return new FileAssociationResult(associations.IsRegistered(), failure);
        }
    });

    private void Store(bool? disabled)
    {
        if (disabled is { } value) settings.SetBool(DisabledKey, value);
        else settings.Remove(DisabledKey);
        (settings as JsonFileSettingsStore)?.Flush();
    }
}
