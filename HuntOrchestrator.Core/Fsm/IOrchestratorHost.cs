using System.Numerics;
using HuntOrchestrator.Core.Gates;
using HuntOrchestrator.Core.Models;

namespace HuntOrchestrator.Core.Fsm;

public readonly record struct PlayerObservation(
    bool IsLoggedIn,
    bool IsReady,
    bool IsDead,
    bool InCombat,
    bool IsMounted,
    bool IsFlying,
    bool IsBetweenAreas,
    bool IsCasting,
    uint CurrentWorldId,
    string CurrentWorldName,
    uint CurrentTerritoryId,
    uint CurrentMapId,
    uint CurrentInstance,
    int PartySize,
    Vector3 Position,
    ulong CurrentTargetEntityId = 0);

public readonly record struct TargetWorldObservation(
    bool FoundInObjectTable,
    ulong EntityId,
    string Name,
    Vector3 Position,
    bool IsDead,
    bool InCombat,
    bool HasTarget,
    float HpPercent,
    int PartyMembersEngagingTarget);

public enum PartyFinderJoinStatus
{
    NotStarted = 0,
    Searching = 1,
    Joined = 2,
    FailedNoMatch = 3,
    DryRunCompleted = 4,
}

public interface IOrchestratorHost
{
    DateTime UtcNow { get; }
    PlayerObservation ObservePlayer();
    TargetWorldObservation ObserveTarget(HuntTarget target);
    HuntTarget? FindNearbyAliveHuntMob(float maxDistanceMeters, OrchestratorSettings settings);

    // Lifestream
    bool IsLifestreamAvailable { get; }
    bool IsLifestreamBusy { get; }
    bool TryStartWorldTravel(uint worldId, string worldName, bool allowCrossDataCenter, out string error);
    bool TryTeleportToZoneNearestAetheryte(uint territoryId, Vector2 mapCoords, out string error, string? preferredAetheryteName = null);
    bool TryTeleportToCloserAetheryteInSameZone(uint territoryId, Vector3 playerWorldPos, Vector2 targetMapCoords, float minAdvantageCoords, out string detail);
    bool TryChangeInstance(uint instance, out string error);
    void AbortLifestream();

    // Party & Character Actions
    void LeaveParty();
    void TryMount(uint mountId);
    void TryDismount();
    void TryJumpTakeOff();
    bool TryTargetEntity(ulong entityId);
    void TryStartAutoAttack();
    void ApplySoloFallbackPrep(OrchestratorSettings settings);

    // Party Finder
    void BeginPartyFinderJoin(HuntTarget target, OrchestratorSettings settings);
    PartyFinderJoinStatus PollPartyFinderJoin(HuntTarget target, OrchestratorSettings settings, out string statusDetail);
    void CancelPartyFinderJoin();

    // Navex
    bool IsNavexAvailable { get; }
    bool IsNavexReady { get; }
    bool IsNavexFlightReady { get; }
    bool IsNavexMoving { get; }
    Vector3? ResolveTargetToWorld(HuntTarget target);
    Vector3? QueryNearestFlightPoint(Vector3 point);
    Vector3? QueryNearestGroundPoint(Vector3 point);
    bool TryNavexMoveTo(Vector3 destination, bool fly, float tolerance, out string error);
    void StopNavex();

    // AEAssist 4
    bool IsAEAssistAvailable { get; }
    bool IsAEAssistActive { get; }
    bool TryEnableAEAssist(OrchestratorSettings settings, out string error);
    void DisableAEAssist(OrchestratorSettings settings, bool useNoCastingLock);
}
