using SubtitleAdder.Core;

namespace SubtitleAdder;

/// <summary>The registration in the user's registry hive, for <see cref="FileAssociationSwitch"/>.</summary>
internal sealed class WindowsFileAssociations : IFileAssociations
{
    public bool IsRegistered() => FileAssociationRegistrar.IsRegistered();

    public void Register() => FileAssociationRegistrar.Register();

    public void Unregister() => FileAssociationRegistrar.Unregister();
}
