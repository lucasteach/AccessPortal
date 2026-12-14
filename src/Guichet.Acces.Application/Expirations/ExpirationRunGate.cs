namespace Guichet.Acces.Application.Expirations;

public sealed class ExpirationRunGate
{
    public SemaphoreSlim Semaphore { get; } = new(1, 1);
}
