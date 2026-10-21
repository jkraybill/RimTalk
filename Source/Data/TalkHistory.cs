using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using RimTalk.Source.Data;
using RimTalk.Util;
using Verse;

namespace RimTalk.Data;

public static class TalkHistory
{
    private static readonly ConcurrentDictionary<int, List<(Role role, string message, int tick)>> MessageHistory = new();
    private static readonly ConcurrentDictionary<Guid, int> SpokenTickCache = new() { [Guid.Empty] = 0 };
    // Upstream's ignored response texts, stamped and pruned like the rest (rim-universe #3).
    private static readonly ConcurrentDictionary<string, int> IgnoredTexts = new();


    /// <summary>
    /// Who said each generated line. rim-universe S169.
    ///
    /// Needed because a reply's RECIPIENT is the speaker of the line it answers, and
    /// that was the only fact missing when CreateInteraction had to decide who a line
    /// was addressed to. It had been falling back to the speaker themselves, which
    /// logs every ordinary two-person exchange as a monologue.
    ///
    /// Names rather than Pawns: this is written from the streaming callback, off the
    /// main thread, and holding pawn references there is how the rest of this file
    /// learned not to.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, string> SpeakerCache = new();

    public static void RecordSpeaker(Guid id, string name)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(name)) return;
        SpeakerCache[id] = name;
    }

    public static string GetSpeaker(Guid id) =>
        id != Guid.Empty && SpeakerCache.TryGetValue(id, out var name) ? name : null;

    /// <summary>
    /// rim-universe #3. This was a ConcurrentBag, which is not a set: it has no hash
    /// index, so Contains walks the whole thing. IsTalkIgnored is called on the
    /// DISPLAY path for every generated talk, and the bag grows by one Guid every
    /// time a user request pre-empts a queue — which is every player-initiated
    /// conversation. A long session turns the interaction the player uses most into a
    /// linear scan over thousands of entries.
    ///
    /// A dictionary makes it O(1). <see cref="Prune"/> makes it bounded, which the
    /// bag never was: TalkHistory.Clear() only ever cleared MessageHistory.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, int> IgnoredTickCache = new();

    /// <summary>
    /// Two in-game days. A talk that could have been displayed two days ago cannot be
    /// displayed now — the response objects it refers to are long gone — so anything
    /// older is dead weight in both caches.
    /// </summary>
    public const int RememberTicks = 120000;   // GenDate.TicksPerDay * 2

    /// <summary>Only walk the caches when one of them has grown enough to be worth it.</summary>
    public const int PruneAbove = 512;

    // Add a new talk with the current game tick
    public static void AddSpoken(Guid id)
    {
        SpokenTickCache.TryAdd(id, GenTicks.TicksGame);
        Prune();
    }

    public static void AddIgnored(Guid id)
    {
        IgnoredTickCache.TryAdd(id, GenTicks.TicksGame);
        var log = ApiHistory.GetApiLog(id);
        if (log != null)
        {
            log.SpokenTick = -1;
            if (!string.IsNullOrWhiteSpace(log.Response))
                IgnoredTexts.TryAdd(log.Response, GenTicks.TicksGame);
        }
        Prune();
    }

    public static int GetSpokenTick(Guid id)
    {
        return SpokenTickCache.TryGetValue(id, out var tick) ? tick : -1;
    }

    public static bool IsTalkIgnored(Guid id)
    {
        return IgnoredTickCache.ContainsKey(id);
    }

    /// <summary>
    /// Drop entries older than <see cref="RememberTicks"/>. rim-universe #3: both
    /// caches held one entry per talk for the entire session and neither was ever
    /// trimmed. Guid.Empty is seeded at tick 0 and must survive — it is the sentinel
    /// for "no parent talk", and pruning it makes every root talk look unspoken.
    /// </summary>
    static void Prune()
    {
        var now = GenTicks.TicksGame;
        if (SpokenTickCache.Count <= PruneAbove && IgnoredTickCache.Count <= PruneAbove && IgnoredTexts.Count <= PruneAbove) return;

        foreach (var pair in SpokenTickCache)
            if (pair.Key != Guid.Empty && TalkCacheMath.Expired(pair.Value, now, RememberTicks))
                SpokenTickCache.TryRemove(pair.Key, out _);

        foreach (var pair in IgnoredTickCache)
            if (TalkCacheMath.Expired(pair.Value, now, RememberTicks))
                IgnoredTickCache.TryRemove(pair.Key, out _);

        foreach (var pair in IgnoredTexts)
            if (TalkCacheMath.Expired(pair.Value, now, RememberTicks))
                IgnoredTexts.TryRemove(pair.Key, out _);
    }

    public static void AddMessageHistory(Pawn pawn, string request, string response)
    {
        var messages = MessageHistory.GetOrAdd(pawn.thingIDNumber, _ => []);
        int tick = Current.ProgramState == ProgramState.Playing ? GenTicks.TicksGame : 0;

        lock (messages)
        {
            if (!string.IsNullOrWhiteSpace(request))
                messages.Add((Role.User, request, tick));
            if (!string.IsNullOrWhiteSpace(response))
                messages.Add((Role.AI, response, tick));
            EnsureMessageLimit(messages);
        }
    }

    public static int GetLastMessageTick(Pawn pawn)
    {
        if (pawn == null || !MessageHistory.TryGetValue(pawn.thingIDNumber, out var history))
            return -1;

        lock (history)
        {
            return history.Count > 0 ? history[^1].tick : -1;
        }
    }

    public static int GetHistoryCount(Pawn pawn)
    {
        if (pawn == null || !MessageHistory.TryGetValue(pawn.thingIDNumber, out var history))
            return 0;

        lock (history)
        {
            return history.Count;
        }
    }

    public static List<(Role role, string message)> GetMessageHistory(List<Pawn> pawns, bool simplified = false)
    {
        if (pawns == null || pawns.Count == 0) return [];
        if (pawns.Count == 1) return GetMessageHistory(pawns[0], simplified);

        int currentTick = Current.ProgramState == ProgramState.Playing ? GenTicks.TicksGame : 0;
        const int cutoffTicks = 20000; // 8 in-game hours (2500 ticks/hr * 8)

        // 1. Gather all conversation entries across participating pawns
        var merged = new List<(Role role, string message, int tick)>();
        var seen = new HashSet<string>();

        for (int i = 0; i < pawns.Count; i++)
        {
            var p = pawns[i];
            if (p == null || !MessageHistory.TryGetValue(p.thingIDNumber, out var history))
                continue;

            lock (history)
            {
                for (int j = 0; j < history.Count; j++)
                {
                    var msg = history[j];
                    if (currentTick > 0 && msg.tick > 0 && (currentTick - msg.tick) > cutoffTicks)
                        continue;

                    // Deduplicate identical message entries (e.g. shared across conversation participants)
                    string key = $"{msg.tick}_{(int)msg.role}_{msg.message}";
                    if (seen.Add(key))
                    {
                        merged.Add(msg);
                    }
                }
            }
        }

        if (merged.Count == 0) return [];

        // 2. Sort chronologically (earlier tick first; User prompt before AI response if same tick)
        merged.Sort((a, b) =>
        {
            int tickCmp = a.tick.CompareTo(b.tick);
            if (tickCmp != 0) return tickCmp;
            if (a.role == Role.User && b.role != Role.User) return -1;
            if (a.role != Role.User && b.role == Role.User) return 1;
            return 0;
        });

        // 3. Ensure limit (conversation groups) and alternating structure
        EnsureMessageLimit(merged);

        // 4. Build output formatted list
        return FormatHistoryMessages(merged, currentTick, simplified);
    }

    public static List<(Role role, string message)> GetMessageHistory(Pawn pawn, bool simplified = false)
    {
        if (pawn == null || !MessageHistory.TryGetValue(pawn.thingIDNumber, out var history))
            return [];
            
        int currentTick = Current.ProgramState == ProgramState.Playing ? GenTicks.TicksGame : 0;
        const int cutoffTicks = 20000; // 8 in-game hours (2500 ticks/hr * 8)

        List<(Role role, string message, int tick)> snapshot;
        lock (history)
        {
            if (history.Count == 0) return [];
            snapshot = new List<(Role role, string message, int tick)>(history.Count);
            for (int i = 0; i < history.Count; i++)
            {
                var msg = history[i];
                if (currentTick > 0 && msg.tick > 0 && (currentTick - msg.tick) > cutoffTicks)
                    continue;

                snapshot.Add(msg);
            }
        }

        return FormatHistoryMessages(snapshot, currentTick, simplified);
    }

    private static List<(Role role, string message)> FormatHistoryMessages(
        List<(Role role, string message, int tick)> rawMessages,
        int currentTick,
        bool simplified)
    {
        if (rawMessages == null || rawMessages.Count == 0) return [];

        var result = new List<(Role role, string message)>(rawMessages.Count);
        for (int i = 0; i < rawMessages.Count; i++)
        {
            var msg = rawMessages[i];
            if (simplified)
            {
                if (msg.role == Role.AI)
                {
                    int elapsed = (currentTick > 0 && msg.tick > 0) ? (currentTick - msg.tick) : -1;
                    var content = BuildAssistantHistoryText(msg.message, elapsed);
                    if (!string.IsNullOrWhiteSpace(content))
                        result.Add((msg.role, content));
                }
                else
                {
                    // Retain causal triggers (prompt/topic/intent) to prevent context amnesia during emotional escalation (Approach B').
                    // See: Docs/dialogue-history-architecture.md
                    var trigger = msg.message?.Trim();
                    if (!string.IsNullOrWhiteSpace(trigger))
                    {
                        var formatted = trigger.StartsWith("prompt:", StringComparison.OrdinalIgnoreCase) ? trigger : $"prompt: {trigger}";
                        result.Add((msg.role, formatted));
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(msg.message))
            {
                result.Add((msg.role, msg.message));
            }
        }

        return result;
    }

    /// <summary>
    /// Builds a compact causal prompt string from the dialogue request without environment/nearby/meta bloat.
    /// Strips transient ambient data (nearby, wealth, room) to reduce tokens and prevent hallucinating outdated items.
    /// See: Docs/dialogue-history-architecture.md
    /// </summary>
    public static string BuildCausalSummary(TalkRequest talkRequest, string intent, string topic)
    {
        if (talkRequest == null) return "";

        if (talkRequest.TalkType.IsFromUser() || talkRequest.IsAnnouncement)
            return (talkRequest.RawPrompt ?? topic ?? "").Trim();

        // For events and quests, record only the compact incident label in history (avoids bloating multi-turn context)
        if (talkRequest.TalkType is TalkType.Event or TalkType.QuestOffer or TalkType.QuestEnd)
        {
            return ExtractEventLabel(talkRequest.Prompt ?? topic);
        }

        if (!string.IsNullOrWhiteSpace(topic))
            return topic.Trim();

        if (!string.IsNullOrWhiteSpace(intent))
            return intent.Trim();

        return (talkRequest.RawPrompt ?? "").Trim();
    }

    private static string ExtractEventLabel(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Incident";

        var firstLine = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        if (firstLine.StartsWith("(") && firstLine.Contains(":"))
        {
            int colonIdx = firstLine.IndexOf(':');
            int closeParen = firstLine.LastIndexOf(')');
            if (colonIdx >= 0 && closeParen > colonIdx)
            {
                string extracted = firstLine.Substring(colonIdx + 1, closeParen - colonIdx - 1).Trim();
                if (!string.IsNullOrEmpty(extracted))
                {
                    string target = ExtractTargetSuffix(text);
                    return !string.IsNullOrEmpty(target) && !extracted.Contains(target)
                        ? $"{extracted} {target}"
                        : extracted;
                }
            }
        }

        var cleaned = text.Trim();
        int openBracket = cleaned.IndexOf('[');
        int closeBracket = cleaned.IndexOf(']');
        if (openBracket >= 0)
        {
            int end = closeBracket > openBracket ? closeBracket : cleaned.Length;
            cleaned = cleaned.Substring(openBracket + 1, end - openBracket - 1).Trim();
        }
        var bodyLine = cleaned.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(bodyLine)) return "Incident";
        if (bodyLine.Length > 60) bodyLine = bodyLine.Substring(0, 57) + "...";
        return bodyLine;
    }

    private static string ExtractTargetSuffix(string text)
    {
        int targetIdx = text.IndexOf("(Target:", StringComparison.OrdinalIgnoreCase);
        if (targetIdx >= 0)
        {
            int endParen = text.IndexOf(')', targetIdx);
            if (endParen > targetIdx)
            {
                return text.Substring(targetIdx, endParen - targetIdx + 1).Trim();
            }
        }
        return null;
    }

    private static void EnsureMessageLimit(List<(Role role, string message, int tick)> messages)
    {
        int maxMessages = Settings.Get()?.Context?.ConversationHistoryCount ?? 2;
        while (messages.Count > maxMessages * 2)
        {
            messages.RemoveAt(0);
        }
    }

    private static string CleanHistoryText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = CommonUtil.StripFormattingTags(text);
        return cleaned.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Trim();
    }

    private static string BuildAssistantHistoryText(string response, int elapsedTicks = -1)
    {
        if (string.IsNullOrWhiteSpace(response)) return "";

        var lines = new List<string>();
        var trimmed = response.Trim();

        if (trimmed.StartsWith("["))
        {
            try
            {
                var parsed = JsonUtil.DeserializeFromJson<List<TalkResponse>>(trimmed);
                if (parsed != null)
                {
                    foreach (var r in parsed)
                    {
                        if (r == null || (!string.IsNullOrWhiteSpace(r.Text) && IgnoredTexts.ContainsKey(r.Text))) continue;
                        var text = r.Text;
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        var name = r.Name;
                        lines.Add(string.IsNullOrWhiteSpace(name) ? text : $"{name}: {text}");
                    }
                    return lines.Count > 0 ? string.Join("\n", lines) : "";
                }
            }
            catch
            {
                lines.Clear();
            }
        }
        else if (trimmed.StartsWith("{"))
        {
            try
            {
                var single = JsonUtil.DeserializeFromJson<TalkResponse>(trimmed);
                if (single != null)
                {
                    if (!string.IsNullOrWhiteSpace(single.Text) && IgnoredTexts.ContainsKey(single.Text))
                        return "";
                    if (!string.IsNullOrWhiteSpace(single.Text))
                    {
                        var name = single.Name;
                        return string.IsNullOrWhiteSpace(name) ? single.Text : $"{name}: {single.Text}";
                    }
                    return "";
                }
            }
            catch
            {
            }
        }

        if (lines.Count == 0)
        {
            lines.Add(response);
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Wipes everything. Called when a game is loaded, before <see cref="Restore"/>
    /// puts the saved history back, and by the debug window on demand.
    /// </summary>
    public static void Clear()
    {
        SpeakerCache.Clear();
        MessageHistory.Clear();
        IgnoredTickCache.Clear();
        IgnoredTexts.Clear();
        // clearing spokenCache may block child talks waiting to display
    }
}
