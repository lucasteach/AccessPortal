namespace Guichet.Acces.Web.Security;

public sealed class GuichetDataProtectionOptions
{
    public string StorageMode { get; set; } = "Auto";

    public string KeysPath { get; set; } = "App_Data/keys";

    public bool? ProtectWithDpapi { get; set; }

    public bool UseDatabaseStorage(bool isMultiNodeDatabase) =>
        StorageMode.Trim().ToLowerInvariant() switch
        {
            "database" => true,
            "filesystem" => false,
            "auto" or "" => isMultiNodeDatabase,
            _ => false
        };

    public bool ShouldProtectWithDpapi(bool useDatabaseStorage) =>
        ProtectWithDpapi ?? (!useDatabaseStorage && OperatingSystem.IsWindows());

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        var mode = StorageMode?.Trim().ToLowerInvariant() ?? string.Empty;

        if (mode is not ("auto" or "filesystem" or "database" or ""))
        {
            errors.Add(
                $"Guichet:DataProtection:StorageMode « {StorageMode} » est invalide (Auto, FileSystem ou Database).");
        }

        if (mode != "database" && string.IsNullOrWhiteSpace(KeysPath))
        {
            errors.Add("Guichet:DataProtection:KeysPath est requis.");
        }

        return errors;
    }
}
