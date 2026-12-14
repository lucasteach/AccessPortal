namespace Guichet.Acces.Application.Maintenance;

public sealed class BackupOptions
{
    public bool Enabled { get; set; } = true;

    public bool RunOnStartup { get; set; } = true;

    public string Directory { get; set; } = "App_Data/backups";

    public int IntervalHours { get; set; } = 24;

    public int RetentionDays { get; set; } = 14;

    public int MaxAgeHours { get; set; } = 36;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(Directory))
        {
            errors.Add("Guichet:Backup:Directory est requis.");
        }

        if (IntervalHours is < 1 or > 720)
        {
            errors.Add("Guichet:Backup:IntervalHours doit être compris entre 1 et 720.");
        }

        if (RetentionDays is < 1 or > 3650)
        {
            errors.Add("Guichet:Backup:RetentionDays doit être compris entre 1 et 3650.");
        }

        if (MaxAgeHours is < 1 or > 720)
        {
            errors.Add("Guichet:Backup:MaxAgeHours doit être compris entre 1 et 720.");
        }

        return errors;
    }
}
