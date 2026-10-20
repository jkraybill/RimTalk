using System;
using System.Collections.Generic;
using System.Linq;
using RimTalk.Data;
using RimTalk.Source.Data;
using RimWorld;
using Verse;

namespace RimTalk.Service;

public class PawnSelector
{
    private const float HearingRange = 10f;
    private const float AnnouncementHearingRange = 30f;
    private const float ViewingRange = 20f;

    public enum DetectionType
    {
        Hearing,
        Viewing,
    }

    private static List<Pawn> GetNearbyPawnsInternal(Pawn pawn1, Pawn pawn2 = null,
        DetectionType detectionType = DetectionType.Hearing, bool onlyTalkable = false, bool isAnnouncement = false)
    {
        if (pawn1 == null || !pawn1.Spawned) return [];

        int configuredCount = Settings.Get()?.Context?.MaxPawnContextCount ?? 3;
        // Keep candidate pool generous (floor of 10) so downstream callers have enough candidates before final Take(MaxPawnContextCount)
        int effectiveMaxResults = Math.Max(10, configuredCount);

        float baseRange = detectionType == DetectionType.Hearing 
            ? isAnnouncement ? AnnouncementHearingRange : HearingRange 
            : ViewingRange;
        PawnCapacityDef capacityDef = detectionType == DetectionType.Hearing
            ? PawnCapacityDefOf.Hearing
            : PawnCapacityDefOf.Sight;

        var room1 = pawn1.GetRoom();
        var room2 = pawn2?.GetRoom();
        var pos1 = pawn1.Position;
        var pos2 = pawn2?.Position ?? IntVec3.Invalid;
        bool hasPawn2 = pawn2 != null;

        return Cache.Keys
            .Where(p => p != pawn1 && p != pawn2)
            .Where(p => !onlyTalkable || Cache.Get(p)?.CanGenerateTalk() == true)
            .Where(p =>
            {
                var capacityLevel = p.health?.capacities?.GetLevel(capacityDef) ?? 0f;
                if (capacityLevel <= 0.0f) return false;

                var detectionDistance = baseRange * capacityLevel;
                var room = p.GetRoom();

                bool nearPawn1 = room == room1 &&
                                 p.Position.InHorDistOf(pos1, detectionDistance);

                if (!hasPawn2) return nearPawn1;

                bool nearPawn2 = room == room2 &&
                                 p.Position.InHorDistOf(pos2, detectionDistance);

                return nearPawn1 || nearPawn2;
            })
            .OrderBy(p => !hasPawn2
                ? pos1.DistanceToSquared(p.Position)
                : Math.Min(pos1.DistanceToSquared(p.Position), pos2.DistanceToSquared(p.Position)))
            .Take(effectiveMaxResults)
            .ToList();
    }

    public static List<Pawn> GetNearByTalkablePawns(Pawn pawn1, Pawn pawn2 = null,
        DetectionType detectionType = DetectionType.Hearing)
    {
        return GetNearbyPawnsInternal(pawn1, pawn2, detectionType, onlyTalkable: true);
    }

    public static List<Pawn> GetAllNearByPawns(Pawn pawn1, Pawn pawn2 = null, bool isAnnouncement = false)
    {
        return GetNearbyPawnsInternal(pawn1, pawn2, DetectionType.Hearing, onlyTalkable: false, isAnnouncement: isAnnouncement);
    }

    /// <summary>
    /// Who speaks next.
    ///
    /// rim-universe #40. This used to rank user requests and nothing else, so a pawn
    /// who had just made a remark to somebody had exactly the same claim on the next
    /// generation as one asleep across the map — a weighted coin flip. Chitchat
    /// requests expire in 20 seconds, so most of them died unserved and the line that
    /// did appear was a pool event narrated by whoever the flip picked. That is why
    /// the generated line arrived before the interaction that caused it and was about
    /// neither.
    ///
    /// The ranking itself lives in <see cref="TalkPriority"/>, which is pure and
    /// tested; this reads the game and hands it the facts.
    /// </summary>
    public static Pawn SelectNextAvailablePawn()
    {
        var byId = new Dictionary<int, Pawn>();
        var candidates = new List<TalkCandidate>();
        var talkReadyPawns = new List<Pawn>();

        foreach (var pawn in Cache.Keys)
        {
            var pawnState = Cache.Get(pawn);
            if (pawnState == null) continue;

            var canTalk = pawnState.CanGenerateTalk();
            if (canTalk) talkReadyPawns.Add(pawn);

            byId[pawn.thingIDNumber] = pawn;
            candidates.Add(Describe(pawn, pawnState, canTalk));
        }

        var preferred = TalkPriority.Preferred(candidates);
        if (preferred != null && byId.TryGetValue(preferred.PawnId, out var chosen))
            return chosen;

        // Nobody has anything to answer. An ordinary, unprompted moment.
        return talkReadyPawns.Any() ? Cache.GetRandomWeightedPawn(talkReadyPawns) : null;
    }

    static TalkCandidate Describe(Pawn pawn, PawnState state, bool canTalk)
    {
        var c = new TalkCandidate
        {
            PawnId = pawn.thingIDNumber,
            CanTalk = canTalk,
            OldestUserTick = int.MaxValue,
            OldestUrgentTick = int.MaxValue,
            OldestPendingTick = int.MaxValue,
        };

        foreach (var req in state.TalkRequests)
        {
            // A request that has already lapsed is not something to answer; leaving it
            // in the ranking would pin the selector to a pawn whose reason to speak is
            // gone. GetNextTalkRequest sweeps them on read.
            if (req == null || req.IsExpired()) continue;

            if (req.TalkType.IsFromUser())
            {
                c.HasUserRequest = true;
                c.OldestUserTick = Math.Min(c.OldestUserTick, req.CreatedTick);
            }
            else if (req.TalkType == TalkType.Urgent)
            {
                c.HasUrgentRequest = true;
                c.OldestUrgentTick = Math.Min(c.OldestUrgentTick, req.CreatedTick);
            }
            else
            {
                c.HasPendingRequest = true;
                c.OldestPendingTick = Math.Min(c.OldestPendingTick, req.CreatedTick);
            }
        }
        return c;
    }
}