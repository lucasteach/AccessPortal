namespace Guichet.Acces.Domain.AccessRequests;

public enum SodEnforcementMode
{
    Warning,
    Block
}

public sealed record SodRule(
    string Id,
    string Name,
    string LeftScope,
    string RightScope,
    SodEnforcementMode Mode,
    string Description,
    bool Enabled = true)
{
    public bool MatchesPair(string scopeA, string scopeB)
    {
        if (!Enabled
            || string.IsNullOrWhiteSpace(scopeA)
            || string.IsNullOrWhiteSpace(scopeB))
        {
            return false;
        }

        return (LeftScope.Equals(scopeA.Trim(), StringComparison.OrdinalIgnoreCase)
                && RightScope.Equals(scopeB.Trim(), StringComparison.OrdinalIgnoreCase))
               || (LeftScope.Equals(scopeB.Trim(), StringComparison.OrdinalIgnoreCase)
                   && RightScope.Equals(scopeA.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record SodViolation(
    string RuleId,
    string RuleName,
    string RequestedScope,
    string ConflictingScope,
    string ConflictSource,
    SodEnforcementMode Mode,
    string Description);
