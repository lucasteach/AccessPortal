namespace Guichet.Acces.Application.Imports;

public sealed class ImportOptions
{
    public int MaxRows { get; set; } = 500;

    public long MaxFileBytes { get; set; } = 1_048_576;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (MaxRows is < 1 or > 5000)
        {
            errors.Add("Guichet:Imports:MaxRows doit être compris entre 1 et 5000.");
        }

        if (MaxFileBytes is < 1024 or > 10_485_760)
        {
            errors.Add("Guichet:Imports:MaxFileBytes doit être compris entre 1024 et 10485760.");
        }

        return errors;
    }
}
