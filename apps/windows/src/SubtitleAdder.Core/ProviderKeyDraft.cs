using static SubtitleAdder.Core.Strings;

namespace SubtitleAdder.Core;

/// <summary>
/// What the edit form of a provider does with the API key, and what it says about it before saving. As in the macOS app
/// (<c>ProviderDraft</c>) the stored key is never copied into the key field: an empty field keeps it, unless the address now
/// names another server.
/// </summary>
/// <param name="saved">The provider being edited; <c>null</c> for a new one.</param>
/// <param name="typed">The text of the key field.</param>
/// <param name="address">The text of the address field.</param>
/// <param name="removeStored">The user asked to delete the stored key.</param>
public sealed class ProviderKeyDraft(TranslationProviderProfile? saved, string? typed, string? address, bool removeStored = false)
{
    private readonly string _typed = (typed ?? "").Trim();
    private readonly string _address = (address ?? "").Trim();

    /// <summary>There is a stored key, or there may be one that cannot be read.</summary>
    private bool HasStoredKey =>
        saved is not null && (saved.ApiKey.Length > 0 || saved.KeyStatus is ApiKeyStatus.Unreadable or ApiKeyStatus.Withheld);

    private bool StoredKeyMayFollow =>
        saved is not null &&
        TranslationProviderManager.KeyMayFollow(
            saved.KeyStatus == ApiKeyStatus.Withheld ? saved.KeyBaseUrl ?? "" : saved.BaseUrl, _address);

    private bool KeepsStoredKey => HasStoredKey && _typed.Length == 0 && !removeStored;

    /// <summary>
    /// Saving will remove (or stop using) the stored key: the address names another server and no new key was typed.
    /// </summary>
    public bool DropsStoredKeyForNewAddress =>
        KeepsStoredKey && !StoredKeyMayFollow && TranslationProviderManager.ParseServer(_address) is not null;

    /// <summary>What <see cref="TranslationProviderManager.UpdateProvider"/> gets: <c>null</c> when nothing was typed.</summary>
    public string? KeyToSave => _typed.Length > 0 || saved is null || removeStored ? _typed : null;

    /// <summary>The key a connection test of the form sends: the typed one, or the stored one if it may go to this address.</summary>
    public string KeyToTest => _typed.Length > 0 ? _typed : KeepsStoredKey && StoredKeyMayFollow ? saved!.ApiKey : "";

    public bool CanRemoveStoredKey => KeepsStoredKey && saved!.ApiKey.Length > 0 && !DropsStoredKeyForNewAddress;

    /// <summary>The text shown in the empty key field.</summary>
    public string Placeholder
    {
        get
        {
            if (KeepsStoredKey && !DropsStoredKeyForNewAddress)
            {
                if (TranslationProviderProfile.Mask(saved!.ApiKey) is { } masked) return L("Kayıtlı anahtar korunur: %@", masked);
                if (saved.KeyStatus == ApiKeyStatus.Unreadable) return L("Anahtar okunamadı; boş bırakırsan korunur");
            }
            return L("sk-... (Yerel ağ için boş bırakılabilir)");
        }
    }

    /// <summary>What saving does with the stored key; <c>null</c> when there is nothing to say.</summary>
    public string? Note
    {
        get
        {
            if (!HasStoredKey || _typed.Length > 0) return null;
            if (removeStored) return L("Kayıtlı anahtar kaydedilince silinecek.");
            if (DropsStoredKeyForNewAddress) return AddressChangedNote;
            return saved!.KeyStatus == ApiKeyStatus.Unreadable
                ? L("API anahtarı okunamadı. Alan boş bırakılırsa anahtar silinmez.")
                : L("Alan boş bırakılırsa kayıtlı anahtar korunur.");
        }
    }

    internal static string AddressChangedNote =>
        L("Adres değişti: kayıtlı anahtar bu sunucuya gönderilmez, gerekiyorsa yeniden gir.");
}
