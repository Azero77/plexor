using AlphaZero.Shared.Domain;

namespace AlphaZero.Shared.Authorization;

public readonly record struct PermissionRequirement(string Permission, ResourceArn Resource);
