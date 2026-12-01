namespace Ledger.Infrastructure;

/// <summary>
/// One version of an account's details, as its temporal table kept it: in force from ValidFromUtc until ValidToUtc,
/// or still in force if ValidToUtc is null. ChangedBy is the caller who made it; null for versions from before Phase 5.
/// </summary>
public sealed record AccountVersion(string Name, bool AllowOverdraft, string? ChangedBy, DateTime ValidFromUtc, DateTime? ValidToUtc);