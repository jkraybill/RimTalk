using System;
using System.Collections.Generic;
using System.Text;
using RimTalk.PawnMemory;
using RimTalk.Service;
using RimTalk.Util;
using RimWorld;
using Verse;
using Random = UnityEngine.Random;

namespace RimTalk.Data;

public class Hediff_Persona : Hediff
{
    private const string RimtalkHediff = "RimTalk_PersonaData";

    /// <summary>
    /// The longest suppression interval. An entry older than this can never suppress
    /// anything again, so keeping it is pure weight — and this dictionary is scribed,
    /// so the weight lands in the save file. rim-universe #4.
    /// </summary>
    public const int MaxSuppressTicks = 150000;

    private Dictionary<string, int> _spokenThoughtTicks = new();
    private List<MemoryEntry> _memories = new();
    [Unsaved(false)]
    private int _lastImpressionTick = -1;
    [Unsaved(false)]
    private int _lastImpressionTargetId = -1;
    [Unsaved(false)]
    private string _cachedImpression = string.Empty;
    public string Personality;

    /// <summary>
    /// The pawn's own disposition, from their persona. A BASELINE now, not the answer:
    /// rim-universe #16, this was written once in GetOrAddNew and never again, so a
    /// prisoner recruited into the colony kept the 0.2 they were given as a captive
    /// for the rest of their life. Read <see cref="EffectiveTalkWeight"/> instead.
    /// </summary>
    public float TalkInitiationWeight = 1.0f;

    /// <summary>
    /// The baseline, moved by what is true of this pawn right now. Computed on read,
    /// so nothing has to remember to update it when a pawn is recruited, wounded,
    /// exhausted or miserable.
    /// </summary>
    public float EffectiveTalkWeight => TalkWeight.Effective(Facts());

    TalkWeightFacts Facts()
    {
        var p = pawn;
        return new TalkWeightFacts
        {
            Baseline = TalkInitiationWeight,
            Mood = p?.needs?.mood?.CurLevelPercentage,
            Rest = p?.needs?.rest?.CurLevelPercentage,
            Downed = p?.Downed ?? false,
            InMentalState = p?.InMentalState ?? false,
            Consciousness = p?.health?.capacities?.GetLevel(PawnCapacityDefOf.Consciousness),
            // Re-read every time. This is the branch that used to freeze at spawn.
            Captive = (p?.IsPrisoner ?? false) || (p?.IsSlave ?? false),
            Outsider = (p?.IsVisitor() ?? false) || (p?.IsEnemy() ?? false),
        };
    }
    public override bool Visible => false;

    public List<MemoryEntry> Memories => _memories ??= new();
    
    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref Personality, "Personality");
        Scribe_Values.Look(ref TalkInitiationWeight, "TalkInitiationWeight", 1.0f);
        Scribe_Collections.Look(ref _spokenThoughtTicks, "SpokenThoughtTicks", LookMode.Value, LookMode.Value);
        Scribe_Collections.Look(ref _memories, "memories", LookMode.Deep);
        
        if (_spokenThoughtTicks == null)
        {
            _spokenThoughtTicks = new Dictionary<string, int>();
        }
        if (_memories == null)
        {
            _memories = new List<MemoryEntry>();
        }
    }
    
    public static Hediff_Persona GetOrAddNew(Pawn pawn)
    {
        var def = DefDatabase<HediffDef>.GetNamedSilentFail(RimtalkHediff);
        if (pawn?.health?.hediffSet == null || def == null) return null;

        if (pawn.health.hediffSet.GetFirstHediffOfDef(def) is not Hediff_Persona hediff)
        {
            hediff = (Hediff_Persona)HediffMaker.MakeHediff(def, pawn);
        
            // Assign a random personality on creation
            PersonalityData randomPersonalityData =
                pawn.IsMutant ? Constant.PersonaNonHuman
                : pawn.RaceProps.Humanlike ? (pawn.IsBaby() ? Constant.PersonaBaby : Constant.Personalities.RandomElement())
                : pawn.RaceProps.Animal ? Constant.PersonaAnimal
                : pawn.RaceProps.IsMechanoid ? Constant.PersonaMech
                : Constant.PersonaNonHuman;
            hediff.Personality = randomPersonalityData.Persona;
        
            // The captive/outsider discount is no longer baked in here — it moved to
            // TalkWeight.StandingFactor, which is re-read on every query. Baking it
            // in was rim-universe #16: recruit a prisoner and they stayed near-mute
            // forever, because this branch never ran a second time.
            hediff.TalkInitiationWeight = randomPersonalityData.Chattiness;
        
            pawn.health.AddHediff(hediff);
        }
        else if (pawn.RaceProps.Humanlike && !pawn.IsBaby() && PersonaService.IsBabyPersona(hediff.Personality))
        {
            // Transition from baby persona to an adult persona when growing up
            PersonalityData adultData = Constant.Personalities.RandomElement();
            hediff.Personality = adultData.Persona;
            hediff.TalkInitiationWeight = adultData.Chattiness;
        }
    
        // Ensure dictionary is initialized (for both new and existing hediffs)
        hediff._spokenThoughtTicks ??= new Dictionary<string, int>();
    
        return hediff;
    }
    
    /// <summary>
    /// Drop entries that can no longer suppress anything. rim-universe #4: the key is
    /// defName_stageIndex and RimWorld ships several hundred ThoughtDefs, many
    /// multi-stage, so over a long colony every pawn converged on holding most of
    /// them — forever, in every save, because nothing ever pruned this and it is
    /// scribed.
    /// </summary>
    private void Prune(int currentTick)
    {
        if (_spokenThoughtTicks == null || _spokenThoughtTicks.Count == 0) return;

        List<string> dead = null;
        foreach (var pair in _spokenThoughtTicks)
            if (TalkCacheMath.Expired(pair.Value, currentTick, MaxSuppressTicks))
                (dead ??= new List<string>()).Add(pair.Key);

        if (dead == null) return;
        foreach (var key in dead) _spokenThoughtTicks.Remove(key);
    }

    // Check if thought was spoken recently, if not mark it as spoken
    // Returns true if successfully marked (was not spoken recently)
    // Returns false if already spoken recently (within intervalTicks)
    public bool TryMarkAsSpoken(Thought thought)
    {
        string key = $"{thought.def.defName}_{thought.CurStageIndex}";
        int currentTick = Find.TickManager.TicksGame;
    
        // Rand, not UnityEngine.Random. RimWorld seeds Rand so that reloading a save
        // reproduces the same rolls; Unity's generator sits outside that, so two loads
        // of the same save diverged in when a thought became speakable again.
        // rim-universe #4.
        int randomInterval = Rand.Range(60000, MaxSuppressTicks);
    
        if (_spokenThoughtTicks.TryGetValue(key, out int lastTick))
        {
            if (currentTick - lastTick < randomInterval)
            {
                return false; // Already spoken recently
            }
        }
    
        _spokenThoughtTicks[key] = currentTick;
        Prune(currentTick);

        // Also mark for nearby pawns so they don't talk about the same thing
        var nearbyPawns = PawnSelector.GetAllNearByPawns(thought.pawn);
        foreach (var p in nearbyPawns)
        {
            if (p == thought.pawn) continue; 
            var hediff = GetOrAddNew(p);
            if (hediff != null)
            {
                hediff._spokenThoughtTicks[key] = currentTick;
                hediff.Prune(currentTick);
            }
        }

        return true;
    }

    /// <summary>
    /// Records or updates an episodic memory toward another pawn with lazy exponential decay.
    /// </summary>
    public void RecordMemory(int targetPawnId, string targetPawnName, string eventKey, float weight, string note, bool isDirective = false, bool isCoreTrauma = false)
    {
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        PawnMemoryTracker.AddOrUpdateMemory(pawn?.LabelShort, pawn?.thingIDNumber ?? -1, Memories, targetPawnId, targetPawnName, eventKey, weight, note, currentTick, isDirective, isCoreTrauma, false);
    }

    /// <summary>
    /// Records or updates an episodic memory toward another pawn with perspective tracking.
    /// </summary>
    public void RecordMemory(int targetPawnId, string targetPawnName, string eventKey, float weight, string note, MemoryPerspective perspective)
    {
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        PawnMemoryTracker.AddOrUpdateMemory(pawn?.LabelShort, pawn?.thingIDNumber ?? -1, Memories, targetPawnId, targetPawnName, eventKey, weight, note, currentTick, false, false, false, perspective);
    }

    /// <summary>
    /// Records or updates a permanent relationship milestone toward another pawn exempt from time decay.
    /// </summary>
    public void RecordMilestone(int targetPawnId, string targetPawnName, string eventKey, float weight, string note)
    {
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        PawnMemoryTracker.AddOrUpdateMemory(pawn?.LabelShort, pawn?.thingIDNumber ?? -1, Memories, targetPawnId, targetPawnName, eventKey, weight, note, currentTick, isDirective: false, isCoreTrauma: false, isMilestone: true);
    }

    /// <summary>
    /// Records or updates a permanent relationship milestone toward another pawn with perspective tracking.
    /// </summary>
    public void RecordMilestone(int targetPawnId, string targetPawnName, string eventKey, float weight, string note, MemoryPerspective perspective)
    {
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        PawnMemoryTracker.AddOrUpdateMemory(pawn?.LabelShort, pawn?.thingIDNumber ?? -1, Memories, targetPawnId, targetPawnName, eventKey, weight, note, currentTick, isDirective: false, isCoreTrauma: false, isMilestone: true, perspective: perspective);
    }

    /// <summary>
    /// Records or updates a memory with full parameter control.
    /// </summary>
    public void RecordMemory(int targetPawnId, string targetPawnName, string eventKey, float weight, string note, bool isDirective, bool isCoreTrauma, bool isMilestone)
    {
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        PawnMemoryTracker.AddOrUpdateMemory(pawn?.LabelShort, pawn?.thingIDNumber ?? -1, Memories, targetPawnId, targetPawnName, eventKey, weight, note, currentTick, isDirective, isCoreTrauma, isMilestone);
    }

    /// <summary>
    /// Updates active player directives given to this pawn.
    /// Returns true if directives were modified (added, changed, or cleared); returns false if identical to existing directives.
    /// </summary>
    public bool UpdateDirectives(List<string> directives)
    {
        int inputCount = directives?.Count ?? 0;
        int existingCount = 0;
        bool match = true;

        foreach (var t in Memories)
        {
            if (t.IsDirective)
            {
                if (existingCount >= inputCount || !string.Equals(t.Note, directives![existingCount]?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                }
                existingCount++;
            }
        }

        if (match && existingCount == inputCount)
        {
            return false;
        }

        Memories.RemoveAll(m => m.IsDirective);
        if (directives != null)
        {
            int currentTick = Find.TickManager?.TicksGame ?? 0;
            int max = Math.Min(directives.Count, 5);
            for (int i = 0; i < max; i++)
            {
                var text = directives[i];
                if (!string.IsNullOrWhiteSpace(text))
                {
                    PawnMemoryTracker.AddOrUpdateMemory(pawn?.LabelShort, pawn?.thingIDNumber ?? -1, Memories, -999, "Player", $"PlayerDirective_{i}", 90f, text.Trim(), currentTick, isDirective: true);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Records or updates multiple explicit player directives given to this pawn.
    /// Replaces active directives with the newly synthesized atomic rules.
    /// Preserved for strict ABI backward compatibility.
    /// </summary>
    public void RecordDirectives(List<string> directives)
    {
        UpdateDirectives(directives);
    }

    /// <summary>
    /// Records an explicit player directive/command given to this pawn.
    /// Overwrites or reinforces active directive with high retention weight.
    /// </summary>
    public void RecordDirective(string directiveText)
    {
        if (string.IsNullOrWhiteSpace(directiveText)) return;
        RecordDirectives(new List<string> { directiveText });
    }

    /// <summary>
    /// Records an all-pervading emotional trauma or deep grief (e.g. death of spouse, loss of body part).
    /// Preserved for strict ABI backward compatibility.
    /// </summary>
    public void RecordCoreTrauma(string eventKey, float weight, string note)
    {
        RecordCoreTrauma(-1, string.Empty, eventKey, weight, note);
    }

    /// <summary>
    /// Records an all-pervading emotional trauma or deep grief associated with a specific target pawn.
    /// </summary>
    public void RecordCoreTrauma(int targetPawnId, string targetPawnName, string eventKey, float weight, string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        PawnMemoryTracker.AddOrUpdateMemory(pawn?.LabelShort, pawn?.thingIDNumber ?? -1, Memories, targetPawnId, targetPawnName ?? string.Empty, eventKey, weight, note.Trim(), currentTick, isCoreTrauma: true);
    }

    /// <summary>
    /// Retrieves a token-minimal psychological impression directive of the target pawn,
    /// combined with any active player directives and severe core traumas.
    /// </summary>
    public string GetImpressionOf(Pawn targetPawn)
    {
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        int targetId = targetPawn?.thingIDNumber ?? -1;
        if (currentTick == _lastImpressionTick && targetId == _lastImpressionTargetId)
            return _cachedImpression;

        // Synchronize active thoughts from vanilla relationship tab before evaluating impression
        if (targetPawn != null && pawn != null)
        {
            MemoryHookService.SyncActiveSocialThoughts(pawn, targetPawn);
        }

        if (_memories == null || _memories.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();

        // 1. Active Player Directives (if any)
        var directives = PawnMemoryTracker.SelectActiveDirectives(_memories, currentTick);
        if (directives.Count > 0)
        {
            sb.AppendLine(MemoryFormatter.FormatDirectives(directives));
        }

        // 2. Severe Core Trauma / Grief (if any)
        var coreTraumas = PawnMemoryTracker.SelectCoreTraumas(_memories, currentTick);
        if (coreTraumas.Count > 0)
        {
            sb.AppendLine(MemoryFormatter.FormatCoreTraumas(coreTraumas));
        }

        // 2b. Recent Personal Experiences (deeds/crises)
        var personalMemories = PawnMemoryTracker.SelectPersonalMemories(_memories, currentTick);
        if (personalMemories.Count > 0)
        {
            foreach (var t in personalMemories)
            {
                PawnMemoryTracker.MarkRecalled(t, currentTick);
            }
            string personalText = MemoryFormatter.FormatPersonalMemories(personalMemories);
            if (!string.IsNullOrEmpty(personalText))
            {
                sb.AppendLine(personalText);
            }
        }

        // 3. Relational 1:1 Impression toward target
        if (targetPawn != null)
        {
            // 3a. Colony Seniority
            if (pawn?.records != null && targetPawn.records != null)
            {
                int sharedYears = PawnMemoryTracker.CalculateSharedYears(
                    pawn.records.GetValue(RecordDefOf.TimeAsColonistOrColonyAnimal),
                    targetPawn.records.GetValue(RecordDefOf.TimeAsColonistOrColonyAnimal));
                if (sharedYears >= 1)
                {
                    int opinion = pawn.relations?.OpinionOf(targetPawn) ?? 0;
                    sb.AppendLine(MemoryFormatter.FormatSeniority(sharedYears, opinion));
                }
            }

            // 3b. Permanent Relationship Milestone (respecting 1-day fatigue cooldown)
            var milestone = PawnMemoryTracker.SelectMilestone(_memories, targetPawn.thingIDNumber, currentTick);
            if (milestone != null)
            {
                PawnMemoryTracker.MarkRecalled(milestone, currentTick);
                string milestoneText = MemoryFormatter.FormatMilestone(milestone, targetPawn.LabelShort);
                if (!string.IsNullOrEmpty(milestoneText))
                {
                    sb.AppendLine(milestoneText);
                }
            }

            // 3c. Prominent episodic memories
            var topMemories = PawnMemoryTracker.SelectTopRecallMemories(_memories, targetPawn.thingIDNumber, currentTick, maxMemories: 2);
            for (int i = 0; i < topMemories.Count; i++)
            {
                PawnMemoryTracker.MarkRecalled(topMemories[i], currentTick);
            }

            var impression = MemoryFormatter.FormatMemories(targetPawn.LabelShort, topMemories);
            if (!string.IsNullOrEmpty(impression))
            {
                sb.AppendLine(impression);
            }

            // 3d. Recent episodic memories (distinct from prominent memories)
            var recentMemories = PawnMemoryTracker.SelectRecentMemories(_memories, targetPawn.thingIDNumber, currentTick, excludeMemories: topMemories, maxMemories: 2);
            foreach (var t in recentMemories)
            {
                PawnMemoryTracker.MarkRecalled(t, currentTick);
            }

            var recentImpression = MemoryFormatter.FormatRecentMemories(targetPawn.LabelShort, recentMemories);
            if (!string.IsNullOrEmpty(recentImpression))
            {
                sb.AppendLine(recentImpression);
            }
        }

        _lastImpressionTick = currentTick;
        _lastImpressionTargetId = targetId;
        _cachedImpression = sb.ToString().TrimEnd();
        return _cachedImpression;
    }

    /// <summary>
    /// Retrieves relational 1:1 episodic memory impression toward target pawn without directives or core traumas.
    /// Used for additional scene participants.
    /// </summary>
    public string GetRelationalMemoryOf(Pawn targetPawn)
    {
        if (targetPawn == null || pawn == null || _memories == null || _memories.Count == 0)
            return string.Empty;

        MemoryHookService.SyncActiveSocialThoughts(pawn, targetPawn);
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        var sb = new StringBuilder();

        var milestone = PawnMemoryTracker.SelectMilestone(_memories, targetPawn.thingIDNumber, currentTick);
        if (milestone != null)
        {
            PawnMemoryTracker.MarkRecalled(milestone, currentTick);
            string milestoneText = MemoryFormatter.FormatMilestone(milestone, targetPawn.LabelShort);
            if (!string.IsNullOrEmpty(milestoneText))
            {
                sb.AppendLine(milestoneText);
            }
        }

        var topMemories = PawnMemoryTracker.SelectTopRecallMemories(_memories, targetPawn.thingIDNumber, currentTick, maxMemories: 2);
        for (int i = 0; i < topMemories.Count; i++)
        {
            PawnMemoryTracker.MarkRecalled(topMemories[i], currentTick);
        }

        var impression = MemoryFormatter.FormatMemories(targetPawn.LabelShort, topMemories);
        if (!string.IsNullOrEmpty(impression))
        {
            sb.AppendLine(impression);
        }

        var recentMemories = PawnMemoryTracker.SelectRecentMemories(_memories, targetPawn.thingIDNumber, currentTick, excludeMemories: topMemories, maxMemories: 2);
        foreach (var t in recentMemories)
        {
            PawnMemoryTracker.MarkRecalled(t, currentTick);
        }

        var recentImpression = MemoryFormatter.FormatRecentMemories(targetPawn.LabelShort, recentMemories);
        if (!string.IsNullOrEmpty(recentImpression))
        {
            sb.AppendLine(recentImpression);
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Cleans faded memories whose decayed weight is negligible.
    /// Safe to call during pawn sleep or long-interval background checks.
    /// </summary>
    public void CleanFadedMemories()
    {
        if (_memories == null || _memories.Count == 0) return;
        int currentTick = Find.TickManager?.TicksGame ?? 0;
        PawnMemoryTracker.PurgeDecayedMemories(_memories, currentTick, PawnMemoryTracker.DefaultHalfLifeDays, pawn?.LabelShort, pawn?.thingIDNumber ?? -1);
    }
}