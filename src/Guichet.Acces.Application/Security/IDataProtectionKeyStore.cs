namespace Guichet.Acces.Application.Security;

public sealed record DataProtectionKeyRecord(
    string Id,
    string FriendlyName,
    string Xml,
    DateTimeOffset CreatedAt);

public interface IDataProtectionKeyStore
{
    IReadOnlyList<DataProtectionKeyRecord> GetAll();

    void Store(string friendlyName, string xml);
}
