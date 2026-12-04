namespace EmbeddedWorldProbe;

// Only managed BCL types and these value DTOs cross the assembly boundary.
public sealed record WorldRequest(string Name, string WorldPath, string SaveDirectory,
    ushort Marker, int Players, int Warmup, int Ticks, bool SaveOnStop, bool VerifySavedState);

public sealed record WorldObservation(string Name, string ContextName, int ProcessId, int ThreadId,
    uint NativeTick, int MeasuredTicks, ushort TileMarker, string PlayerMarker, string ChestMarker,
    int NpcSlot, int NpcType, int ProjectileSlot, int ProjectileType, int ItemSlot, int ItemType, int ActivePlayers);

public sealed record WorldResult(WorldObservation Initial, WorldObservation Final, int NativeUpdates,
    double WallMs, double P50Ms, double P95Ms, double P99Ms, double P999Ms, double MaxMs, int OverBudget,
    int PreparedMethods, double JitWarmupMs);

public interface IWorldWorker
{
    WorldResult Run(WorldRequest request, Action<WorldObservation> report, CancellationTokenSource stop);
}
