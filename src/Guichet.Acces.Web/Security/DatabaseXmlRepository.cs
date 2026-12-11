using System.Xml.Linq;
using Guichet.Acces.Application.Security;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace Guichet.Acces.Web.Security;

public sealed class DatabaseXmlRepository(IDataProtectionKeyStore keyStore) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements()
    {
        var records = keyStore.GetAll();
        var elements = new List<XElement>(records.Count);
        foreach (var record in records)
        {
            elements.Add(XElement.Parse(record.Xml));
        }

        return elements;
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);
        var name = string.IsNullOrWhiteSpace(friendlyName)
            ? $"key-{Guid.NewGuid():N}"
            : friendlyName;
        keyStore.Store(name, element.ToString(SaveOptions.DisableFormatting));
    }
}
