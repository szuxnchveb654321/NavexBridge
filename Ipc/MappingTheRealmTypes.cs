namespace MappingTheRealm.Ipc;

// Wire-compatible copy of MappingTheRealm 2.0.0.2's documented IPC DTO.
// The namespace and property names are part of the IPC contract: consumers
// compile their own copy of this file, so our provider must expose the same
// full type name and init-only shape.
public sealed record MovementOptions
{
    public bool? UseMount { get; init; }
    public bool? UseMountRoulette { get; init; }
    public uint? MountId { get; init; }
    public bool? UseFlight { get; init; }
    public bool? UseSprint { get; init; }
    public uint? MinMountDistance { get; init; }
    public uint? MinRunDistance { get; init; }
    public bool? UseAetherytes { get; init; }
    public bool? UseAethernet { get; init; }
    public bool? UseWarps { get; init; }
    public bool? UseChocoboPorter { get; init; }
    public bool? UseConnectionCheck { get; init; }
    public int? MinimumGilReserve { get; init; }
    public uint[]? ExcludedAetheryteIds { get; init; }
}
