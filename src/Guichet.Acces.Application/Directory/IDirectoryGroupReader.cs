namespace Guichet.Acces.Application.Directory;

public interface IDirectoryGroupReader
{
    Task<DirectorySnapshot> ReadGroupsAsync(CancellationToken cancellationToken = default);

    Task<DirectoryGroupDetails?> ReadGroupAsync(
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Découvre les groupes dont l'attribut <c>managedBy</c> pointe vers
    /// l'utilisateur identifié par <paramref name="accountName"/>.
    /// Retourne les noms <c>cn</c> des groupes trouvés.
    /// </summary>
    Task<IReadOnlySet<string>> GetManagedGroupsAsync(
        string accountName,
        CancellationToken cancellationToken = default);
}

public sealed class DirectoryUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
