// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace osu.Game.Screens.Edit.Collab
{
    /// <summary>
    /// Per-user local Undo / Redo manager for collaborative editing.
    /// Records only the local user's own finalized edits against the beatmap .osu text,
    /// pairing modified HitObjects and TimingPoints by object identity so that undoing after
    /// another collaborator also edited the same object replaces it in place instead of duplicating it.
    /// </summary>
    public sealed class CollabLocalUndoManager
    {
        private const int max_history = 60;

        private static readonly HashSet<string> list_sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "[Events]",
            "[TimingPoints]",
            "[HitObjects]",
        };

        private readonly List<LocalDelta> undoStack = new List<LocalDelta>();
        private readonly Stack<LocalDelta> redoStack = new Stack<LocalDelta>();

        private string baselineText = string.Empty;

        public bool CanUndo => undoStack.Count > 0;
        public bool CanRedo => redoStack.Count > 0;

        public void Reset(string initialOsuText)
        {
            undoStack.Clear();
            redoStack.Clear();
            baselineText = initialOsuText ?? string.Empty;
        }

        /// <summary>
        /// Updates the baseline after a remote collaborator's edit is applied,
        /// without recording their changes onto the local user's undo stack.
        /// </summary>
        public void SyncBaseline(string currentOsuText)
        {
            baselineText = currentOsuText ?? string.Empty;
        }

        /// <summary>
        /// Computes the diff between the last baseline and the new local .osu text.
        /// If the local user changed anything, pushes a single finalized local delta onto the undo stack.
        /// </summary>
        public bool RecordLocalChange(string newOsuText)
        {
            if (string.IsNullOrEmpty(newOsuText) || string.Equals(newOsuText, baselineText, StringComparison.Ordinal))
                return false;

            if (string.IsNullOrEmpty(baselineText))
            {
                baselineText = newOsuText;
                return false;
            }

            var before = parseOsu(baselineText);
            var after = parseOsu(newOsuText);
            var delta = computeDelta(before, after);

            baselineText = newOsuText;

            if (delta == null)
                return false;

            if (undoStack.Count >= max_history)
                undoStack.RemoveAt(0);

            undoStack.Add(delta);
            redoStack.Clear();
            return true;
        }

        public bool TryUndo(string currentOsuText, out string mergedOsuText)
        {
            mergedOsuText = currentOsuText;

            if (undoStack.Count == 0)
                return false;

            var delta = undoStack[^1];
            undoStack.RemoveAt(undoStack.Count - 1);

            var snapshot = parseOsu(currentOsuText);
            applyDelta(snapshot, delta, reverse: true);
            mergedOsuText = serializeOsu(snapshot);

            redoStack.Push(delta);
            baselineText = mergedOsuText;
            return true;
        }

        public bool TryRedo(string currentOsuText, out string mergedOsuText)
        {
            mergedOsuText = currentOsuText;

            if (redoStack.Count == 0)
                return false;

            var delta = redoStack.Pop();

            var snapshot = parseOsu(currentOsuText);
            applyDelta(snapshot, delta, reverse: false);
            mergedOsuText = serializeOsu(snapshot);

            if (undoStack.Count >= max_history)
                undoStack.RemoveAt(0);

            undoStack.Add(delta);
            baselineText = mergedOsuText;
            return true;
        }

        private static LocalDelta? computeDelta(OsuDocument before, OsuDocument after)
        {
            var delta = new LocalDelta();

            var allListSections = new HashSet<string>(before.ListSections.Keys, StringComparer.OrdinalIgnoreCase);
            allListSections.UnionWith(after.ListSections.Keys);

            foreach (string section in allListSections)
            {
                before.ListSections.TryGetValue(section, out var beforeLines);
                after.ListSections.TryGetValue(section, out var afterLines);

                var (unmatchedBefore, unmatchedAfter) = diffMultiset(beforeLines, afterLines);

                if (unmatchedBefore.Count == 0 && unmatchedAfter.Count == 0)
                    continue;

                if (string.Equals(section, "[HitObjects]", StringComparison.OrdinalIgnoreCase))
                {
                    computeHitObjectDelta(delta, unmatchedBefore, unmatchedAfter);
                }
                else if (string.Equals(section, "[TimingPoints]", StringComparison.OrdinalIgnoreCase))
                {
                    computeTimingPointDelta(delta, unmatchedBefore, unmatchedAfter);
                }
                else
                {
                    foreach (string line in unmatchedAfter)
                        delta.AddedLines.Add((section, line));
                    foreach (string line in unmatchedBefore)
                        delta.RemovedLines.Add((section, line));
                }
            }

            var allKvSections = new HashSet<string>(before.KeyValueSections.Keys, StringComparer.OrdinalIgnoreCase);
            allKvSections.UnionWith(after.KeyValueSections.Keys);

            foreach (string section in allKvSections)
            {
                before.KeyValueSections.TryGetValue(section, out var beforeKv);
                after.KeyValueSections.TryGetValue(section, out var afterKv);

                var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (beforeKv != null)
                {
                    foreach (string k in beforeKv.Keys)
                        allKeys.Add(k);
                }

                if (afterKv != null)
                {
                    foreach (string k in afterKv.Keys)
                        allKeys.Add(k);
                }

                foreach (string key in allKeys)
                {
                    string? oldLine = null;
                    string? newLine = null;
                    beforeKv?.TryGetValue(key, out oldLine);
                    afterKv?.TryGetValue(key, out newLine);

                    if (!string.Equals(oldLine, newLine, StringComparison.Ordinal))
                        delta.ChangedKeys.Add((section, key, oldLine, newLine));
                }
            }

            return delta.IsEmpty ? null : delta;
        }

        private static (List<string> UnmatchedBefore, List<string> UnmatchedAfter) diffMultiset(List<string>? beforeLines, List<string>? afterLines)
        {
            var beforeCounts = countLines(beforeLines);
            var afterCounts = countLines(afterLines);

            var unmatchedBefore = new List<string>();
            var unmatchedAfter = new List<string>();

            var allLines = new HashSet<string>(beforeCounts.Keys, StringComparer.Ordinal);
            allLines.UnionWith(afterCounts.Keys);

            foreach (string line in allLines)
            {
                beforeCounts.TryGetValue(line, out int bc);
                afterCounts.TryGetValue(line, out int ac);

                if (bc > ac)
                {
                    for (int i = 0; i < bc - ac; i++)
                        unmatchedBefore.Add(line);
                }
                else if (ac > bc)
                {
                    for (int i = 0; i < ac - bc; i++)
                        unmatchedAfter.Add(line);
                }
            }

            return (unmatchedBefore, unmatchedAfter);
        }

        private static void computeHitObjectDelta(LocalDelta delta, List<string> unmatchedBefore, List<string> unmatchedAfter)
        {
            var beforeItems = unmatchedBefore.Select(parseHitObjectSignature).ToList();
            var afterItems = unmatchedAfter.Select(parseHitObjectSignature).ToList();

            var usedBefore = new bool[beforeItems.Count];
            var usedAfter = new bool[afterItems.Count];

            // Pass 1: Pair objects with the same Kind and exact/near StartTime (moves, slider edits, hitsound/NC edits).
            pairHitObjects(beforeItems, afterItems, usedBefore, usedAfter, delta,
                (b, a) => b.Kind == a.Kind && Math.Abs(b.Time - a.Time) <= 1.5,
                (b, a) => Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y) + Math.Abs(b.Time - a.Time) * 10.0);

            // Pass 2: Pair remaining objects with the same Kind and exact/near Position (timeline drags).
            pairHitObjects(beforeItems, afterItems, usedBefore, usedAfter, delta,
                (b, a) => b.Kind == a.Kind && Math.Abs(b.X - a.X) <= 1.5 && Math.Abs(b.Y - a.Y) <= 1.5,
                (b, a) => Math.Abs(b.Time - a.Time) + (Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y)) * 10.0);

            // Pass 3: Pair remaining 1-to-1 same-Kind objects moved in both time and space in a single drag.
            int remBeforeCount = usedBefore.Count(u => !u);
            int remAfterCount = usedAfter.Count(u => !u);
            if (remBeforeCount > 0 && remBeforeCount == remAfterCount)
            {
                pairHitObjects(beforeItems, afterItems, usedBefore, usedAfter, delta,
                    (b, a) => b.Kind == a.Kind,
                    (b, a) => Math.Abs(b.Time - a.Time) / 8.0 + Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y));
            }

            for (int i = 0; i < beforeItems.Count; i++)
            {
                if (!usedBefore[i])
                    delta.RemovedHitObjects.Add(new LineEntry(beforeItems[i].Line));
            }

            for (int j = 0; j < afterItems.Count; j++)
            {
                if (!usedAfter[j])
                    delta.AddedHitObjects.Add(new LineEntry(afterItems[j].Line));
            }
        }

        private static void pairHitObjects(
            List<HitObjectSignature> beforeItems,
            List<HitObjectSignature> afterItems,
            bool[] usedBefore,
            bool[] usedAfter,
            LocalDelta delta,
            Func<HitObjectSignature, HitObjectSignature, bool> canMatch,
            Func<HitObjectSignature, HitObjectSignature, double> scoreFunc)
        {
            var candidates = new List<(int B, int A, double Score)>();

            for (int i = 0; i < beforeItems.Count; i++)
            {
                if (usedBefore[i])
                    continue;

                for (int j = 0; j < afterItems.Count; j++)
                {
                    if (usedAfter[j])
                        continue;

                    if (canMatch(beforeItems[i], afterItems[j]))
                        candidates.Add((i, j, scoreFunc(beforeItems[i], afterItems[j])));
                }
            }

            candidates.Sort((x, y) => x.Score.CompareTo(y.Score));

            foreach (var (bIdx, aIdx, _) in candidates)
            {
                if (usedBefore[bIdx] || usedAfter[aIdx])
                    continue;

                usedBefore[bIdx] = true;
                usedAfter[aIdx] = true;
                delta.ModifiedHitObjects.Add(new ModifiedLineEntry(beforeItems[bIdx].Line, afterItems[aIdx].Line));
            }
        }

        private static void computeTimingPointDelta(LocalDelta delta, List<string> unmatchedBefore, List<string> unmatchedAfter)
        {
            var beforeItems = unmatchedBefore.Select(parseTimingPointSignature).ToList();
            var afterItems = unmatchedAfter.Select(parseTimingPointSignature).ToList();

            var usedBefore = new bool[beforeItems.Count];
            var usedAfter = new bool[afterItems.Count];

            for (int i = 0; i < beforeItems.Count; i++)
            {
                int bestJ = -1;
                double bestDt = double.MaxValue;

                for (int j = 0; j < afterItems.Count; j++)
                {
                    if (usedAfter[j])
                        continue;

                    if (beforeItems[i].Uninherited != afterItems[j].Uninherited)
                        continue;

                    double dt = Math.Abs(beforeItems[i].Time - afterItems[j].Time);
                    if (dt <= 1.5 && dt < bestDt)
                    {
                        bestDt = dt;
                        bestJ = j;
                    }
                }

                if (bestJ >= 0)
                {
                    usedBefore[i] = true;
                    usedAfter[bestJ] = true;
                    delta.ModifiedTimingPoints.Add(new ModifiedLineEntry(beforeItems[i].Line, afterItems[bestJ].Line));
                }
            }

            for (int i = 0; i < beforeItems.Count; i++)
            {
                if (!usedBefore[i])
                    delta.RemovedTimingPoints.Add(new LineEntry(beforeItems[i].Line));
            }

            for (int j = 0; j < afterItems.Count; j++)
            {
                if (!usedAfter[j])
                    delta.AddedTimingPoints.Add(new LineEntry(afterItems[j].Line));
            }
        }

        private static void applyDelta(OsuDocument doc, LocalDelta delta, bool reverse)
        {
            var touchedListSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Apply object-aware [HitObjects] changes (prevents duplicating objects edited by another user)
            if (delta.ModifiedHitObjects.Count > 0 || delta.AddedHitObjects.Count > 0 || delta.RemovedHitObjects.Count > 0)
            {
                var list = getOrCreateListSection(doc, "[HitObjects]");
                var usedIndices = new HashSet<int>();

                // 1a. Modified objects -> replace existing object in-place (even if another user modified it since!)
                foreach (var mod in delta.ModifiedHitObjects)
                {
                    string expectedLive = reverse ? mod.AfterLine : mod.BeforeLine;
                    string replacement = reverse ? mod.BeforeLine : mod.AfterLine;

                    int idx = findMatchingHitObjectIndex(list, expectedLive, replacement, usedIndices);
                    if (idx >= 0)
                    {
                        string actualLive = list[idx];
                        list[idx] = replacement;
                        usedIndices.Add(idx);

                        // Update counterpart so immediate Redo/Undo round-trips cleanly back to actualLive without duplicating.
                        if (reverse)
                            mod.AfterLine = actualLive;
                        else
                            mod.BeforeLine = actualLive;
                    }
                    else
                    {
                        // Object was deleted by another user; restore only if not already present.
                        if (!list.Any(l => string.Equals(l, replacement, StringComparison.Ordinal)))
                        {
                            list.Add(replacement);
                            usedIndices.Add(list.Count - 1);
                        }
                    }
                }

                // 1b. Additions / Removals
                var entriesToRemove = reverse ? delta.AddedHitObjects : delta.RemovedHitObjects;
                var entriesToAdd = reverse ? delta.RemovedHitObjects : delta.AddedHitObjects;

                foreach (var entry in entriesToRemove)
                {
                    int idx = findMatchingHitObjectIndex(list, entry.Line, null, usedIndices);
                    if (idx >= 0)
                    {
                        entry.Line = list[idx];
                        list.RemoveAt(idx);
                        adjustUsedIndicesAfterRemoval(usedIndices, idx);
                    }
                }

                foreach (var entry in entriesToAdd)
                {
                    if (!list.Any(l => string.Equals(l, entry.Line, StringComparison.Ordinal)))
                    {
                        list.Add(entry.Line);
                        usedIndices.Add(list.Count - 1);
                    }
                }

                touchedListSections.Add("[HitObjects]");
            }

            // 2. Apply identity-aware [TimingPoints] changes
            if (delta.ModifiedTimingPoints.Count > 0 || delta.AddedTimingPoints.Count > 0 || delta.RemovedTimingPoints.Count > 0)
            {
                var list = getOrCreateListSection(doc, "[TimingPoints]");
                var usedIndices = new HashSet<int>();

                foreach (var mod in delta.ModifiedTimingPoints)
                {
                    string expectedLive = reverse ? mod.AfterLine : mod.BeforeLine;
                    string replacement = reverse ? mod.BeforeLine : mod.AfterLine;

                    int idx = findMatchingTimingPointIndex(list, expectedLive, replacement, usedIndices);
                    if (idx >= 0)
                    {
                        string actualLive = list[idx];
                        list[idx] = replacement;
                        usedIndices.Add(idx);

                        if (reverse)
                            mod.AfterLine = actualLive;
                        else
                            mod.BeforeLine = actualLive;
                    }
                    else if (!list.Any(l => string.Equals(l, replacement, StringComparison.Ordinal)))
                    {
                        list.Add(replacement);
                        usedIndices.Add(list.Count - 1);
                    }
                }

                var entriesToRemove = reverse ? delta.AddedTimingPoints : delta.RemovedTimingPoints;
                var entriesToAdd = reverse ? delta.RemovedTimingPoints : delta.AddedTimingPoints;

                foreach (var entry in entriesToRemove)
                {
                    int idx = findMatchingTimingPointIndex(list, entry.Line, null, usedIndices);
                    if (idx >= 0)
                    {
                        entry.Line = list[idx];
                        list.RemoveAt(idx);
                        adjustUsedIndicesAfterRemoval(usedIndices, idx);
                    }
                }

                foreach (var entry in entriesToAdd)
                {
                    if (!list.Any(l => string.Equals(l, entry.Line, StringComparison.Ordinal)))
                    {
                        list.Add(entry.Line);
                        usedIndices.Add(list.Count - 1);
                    }
                }

                touchedListSections.Add("[TimingPoints]");
            }

            // 3. Apply generic list sections (e.g. [Events])
            var toRemove = reverse ? delta.AddedLines : delta.RemovedLines;
            var toAdd = reverse ? delta.RemovedLines : delta.AddedLines;

            foreach (var (section, line) in toRemove)
            {
                if (!doc.ListSections.TryGetValue(section, out var list))
                    continue;

                int idx = list.FindIndex(l => string.Equals(l, line, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    list.RemoveAt(idx);
                    touchedListSections.Add(section);
                }
            }

            foreach (var (section, line) in toAdd)
            {
                var list = getOrCreateListSection(doc, section);
                if (!list.Any(l => string.Equals(l, line, StringComparison.Ordinal)))
                {
                    list.Add(line);
                    touchedListSections.Add(section);
                }
            }

            foreach (string section in touchedListSections)
            {
                if (!doc.ListSections.TryGetValue(section, out var list))
                    continue;

                if (string.Equals(section, "[HitObjects]", StringComparison.OrdinalIgnoreCase))
                {
                    doc.ListSections[section] = list.OrderBy(extractHitObjectTime).ToList();
                }
                else if (string.Equals(section, "[TimingPoints]", StringComparison.OrdinalIgnoreCase))
                {
                    doc.ListSections[section] = list.OrderBy(extractTimingPointTime).ToList();
                }
            }

            // 4. Apply key-value sections ([General], [Editor], [Metadata], [Difficulty], [Colours])
            foreach (var (section, key, oldLine, newLine) in delta.ChangedKeys)
            {
                string? targetLine = reverse ? oldLine : newLine;

                if (!doc.KeyValueSections.TryGetValue(section, out var kv))
                {
                    if (targetLine == null)
                        continue;

                    kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    doc.KeyValueSections[section] = kv;
                    doc.KeyOrder[section] = new List<string>();
                    if (!doc.SectionOrder.Any(s => string.Equals(s, section, StringComparison.OrdinalIgnoreCase)))
                        doc.SectionOrder.Add(section);
                }

                if (targetLine == null)
                {
                    kv.Remove(key);
                }
                else
                {
                    if (!kv.ContainsKey(key))
                    {
                        if (!doc.KeyOrder.TryGetValue(section, out var order))
                            doc.KeyOrder[section] = order = new List<string>();
                        order.Add(key);
                    }

                    kv[key] = targetLine;
                }
            }
        }

        private static List<string> getOrCreateListSection(OsuDocument doc, string section)
        {
            if (!doc.ListSections.TryGetValue(section, out var list))
            {
                list = new List<string>();
                doc.ListSections[section] = list;
                if (!doc.SectionOrder.Any(s => string.Equals(s, section, StringComparison.OrdinalIgnoreCase)))
                    doc.SectionOrder.Add(section);
            }

            return list;
        }

        private static void adjustUsedIndicesAfterRemoval(HashSet<int> usedIndices, int removedIdx)
        {
            if (usedIndices.Count == 0)
                return;

            var updated = new HashSet<int>();
            foreach (int i in usedIndices)
            {
                if (i < removedIdx)
                    updated.Add(i);
                else if (i > removedIdx)
                    updated.Add(i - 1);
            }

            usedIndices.Clear();
            foreach (int i in updated)
                usedIndices.Add(i);
        }

        private static int findMatchingHitObjectIndex(List<string> list, string primaryLine, string? fallbackLine, HashSet<int> usedIndices)
        {
            // Priority 1: Exact string match
            for (int i = 0; i < list.Count; i++)
            {
                if (!usedIndices.Contains(i) && string.Equals(list[i], primaryLine, StringComparison.Ordinal))
                    return i;
            }

            var primary = parseHitObjectSignature(primaryLine);
            HitObjectSignature? fallback = fallbackLine != null ? parseHitObjectSignature(fallbackLine) : null;

            // Priority 2: Same Kind + exact/near StartTime as primary (handles A -> B -> A edits on same slider/circle)
            int bestIdx = -1;
            double bestScore = double.MaxValue;

            for (int i = 0; i < list.Count; i++)
            {
                if (usedIndices.Contains(i))
                    continue;

                var cand = parseHitObjectSignature(list[i]);
                if (cand.Kind != primary.Kind)
                    continue;

                double dt = Math.Abs(cand.Time - primary.Time);
                if (dt <= 2.0)
                {
                    double score = dt * 10.0 + Math.Abs(cand.X - primary.X) + Math.Abs(cand.Y - primary.Y);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                    }
                }
            }

            if (bestIdx >= 0)
                return bestIdx;

            // Priority 3: Same Kind + exact/near StartTime as fallback (handles time-revert / time-shift by peer)
            if (fallback.HasValue)
            {
                var fb = fallback.Value;
                for (int i = 0; i < list.Count; i++)
                {
                    if (usedIndices.Contains(i))
                        continue;

                    var cand = parseHitObjectSignature(list[i]);
                    if (cand.Kind != fb.Kind)
                        continue;

                    double dt = Math.Abs(cand.Time - fb.Time);
                    if (dt <= 2.0)
                    {
                        double score = dt * 10.0 + Math.Abs(cand.X - fb.X) + Math.Abs(cand.Y - fb.Y);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestIdx = i;
                        }
                    }
                }

                if (bestIdx >= 0)
                    return bestIdx;
            }

            // Priority 4: Same Kind + exact/near Position as primary (handles peer moving the object in time)
            for (int i = 0; i < list.Count; i++)
            {
                if (usedIndices.Contains(i))
                    continue;

                var cand = parseHitObjectSignature(list[i]);
                if (cand.Kind != primary.Kind)
                    continue;

                double dx = Math.Abs(cand.X - primary.X);
                double dy = Math.Abs(cand.Y - primary.Y);
                if (dx <= 2.0 && dy <= 2.0)
                {
                    double score = Math.Abs(cand.Time - primary.Time) + (dx + dy) * 10.0;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                    }
                }
            }

            return bestIdx;
        }

        private static int findMatchingTimingPointIndex(List<string> list, string primaryLine, string? fallbackLine, HashSet<int> usedIndices)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (!usedIndices.Contains(i) && string.Equals(list[i], primaryLine, StringComparison.Ordinal))
                    return i;
            }

            var primary = parseTimingPointSignature(primaryLine);
            TimingPointSignature? fallback = fallbackLine != null ? parseTimingPointSignature(fallbackLine) : null;

            for (int i = 0; i < list.Count; i++)
            {
                if (usedIndices.Contains(i))
                    continue;

                var cand = parseTimingPointSignature(list[i]);
                if (cand.Uninherited == primary.Uninherited && Math.Abs(cand.Time - primary.Time) <= 2.0)
                    return i;
            }

            if (fallback.HasValue)
            {
                var fb = fallback.Value;
                for (int i = 0; i < list.Count; i++)
                {
                    if (usedIndices.Contains(i))
                        continue;

                    var cand = parseTimingPointSignature(list[i]);
                    if (cand.Uninherited == fb.Uninherited && Math.Abs(cand.Time - fb.Time) <= 2.0)
                        return i;
                }
            }

            return -1;
        }

        private static HitObjectSignature parseHitObjectSignature(string line)
        {
            string[] parts = line.Split(',');
            double x = 0, y = 0, time = 0;
            int kind = 0;

            if (parts.Length >= 4)
            {
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x);
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y);
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out time);

                if (int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int typeMask))
                {
                    if ((typeMask & 2) != 0)
                        kind = 2; // Slider
                    else if ((typeMask & 8) != 0)
                        kind = 8; // Spinner
                    else if ((typeMask & 1) != 0)
                        kind = 1; // HitCircle
                }
            }

            return new HitObjectSignature(line, x, y, time, kind);
        }

        private static TimingPointSignature parseTimingPointSignature(string line)
        {
            string[] parts = line.Split(',');
            double time = 0;
            bool uninherited = true;

            if (parts.Length >= 1)
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out time);

            if (parts.Length >= 7 && int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out int u))
                uninherited = u != 0;

            return new TimingPointSignature(line, time, uninherited);
        }

        private static double extractHitObjectTime(string line)
        {
            string[] parts = line.Split(',');
            if (parts.Length >= 3 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double t))
                return t;
            return double.MaxValue;
        }

        private static double extractTimingPointTime(string line)
        {
            string[] parts = line.Split(',');
            if (parts.Length >= 1 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double t))
                return t;
            return double.MaxValue;
        }

        private static Dictionary<string, int> countLines(List<string>? lines)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            if (lines == null)
                return counts;

            foreach (string line in lines)
            {
                counts.TryGetValue(line, out int c);
                counts[line] = c + 1;
            }

            return counts;
        }

        private static OsuDocument parseOsu(string text)
        {
            var doc = new OsuDocument();
            string? currentSection = null;

            string[] rawLines = text.Replace("\r\n", "\n").Split('\n');

            foreach (string raw in rawLines)
            {
                string line = raw.TrimEnd('\r');
                string trimmed = line.Trim();

                if (trimmed.Length == 0)
                    continue;

                if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                {
                    currentSection = trimmed;
                    if (!doc.SectionOrder.Any(s => string.Equals(s, currentSection, StringComparison.OrdinalIgnoreCase)))
                        doc.SectionOrder.Add(currentSection);

                    if (list_sections.Contains(currentSection))
                    {
                        if (!doc.ListSections.ContainsKey(currentSection))
                            doc.ListSections[currentSection] = new List<string>();
                    }
                    else
                    {
                        if (!doc.KeyValueSections.ContainsKey(currentSection))
                        {
                            doc.KeyValueSections[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            doc.KeyOrder[currentSection] = new List<string>();
                        }
                    }

                    continue;
                }

                if (currentSection == null)
                {
                    doc.HeaderLines.Add(line);
                    continue;
                }

                if (list_sections.Contains(currentSection))
                {
                    doc.ListSections[currentSection].Add(line);
                }
                else
                {
                    int colon = line.IndexOf(':');
                    string key = colon > 0 ? line[..colon].Trim() : line;
                    var kv = doc.KeyValueSections[currentSection];
                    if (!kv.ContainsKey(key))
                        doc.KeyOrder[currentSection].Add(key);
                    kv[key] = line;
                }
            }

            return doc;
        }

        private static string serializeOsu(OsuDocument doc)
        {
            var sb = new StringBuilder(4096);

            foreach (string h in doc.HeaderLines)
                sb.AppendLine(h);

            foreach (string section in doc.SectionOrder)
            {
                sb.AppendLine();
                sb.AppendLine(section);

                if (doc.ListSections.TryGetValue(section, out var list))
                {
                    foreach (string line in list)
                        sb.AppendLine(line);
                }
                else if (doc.KeyValueSections.TryGetValue(section, out var kv))
                {
                    var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    if (doc.KeyOrder.TryGetValue(section, out var order))
                    {
                        foreach (string key in order)
                        {
                            if (kv.TryGetValue(key, out string? line) && emitted.Add(key))
                                sb.AppendLine(line);
                        }
                    }

                    foreach (var pair in kv)
                    {
                        if (emitted.Add(pair.Key))
                            sb.AppendLine(pair.Value);
                    }
                }
            }

            return sb.ToString();
        }

        private readonly struct HitObjectSignature
        {
            public readonly string Line;
            public readonly double X;
            public readonly double Y;
            public readonly double Time;
            public readonly int Kind;

            public HitObjectSignature(string line, double x, double y, double time, int kind)
            {
                Line = line;
                X = x;
                Y = y;
                Time = time;
                Kind = kind;
            }
        }

        private readonly struct TimingPointSignature
        {
            public readonly string Line;
            public readonly double Time;
            public readonly bool Uninherited;

            public TimingPointSignature(string line, double time, bool uninherited)
            {
                Line = line;
                Time = time;
                Uninherited = uninherited;
            }
        }

        private sealed class LineEntry
        {
            public string Line;

            public LineEntry(string line)
            {
                Line = line;
            }
        }

        private sealed class ModifiedLineEntry
        {
            public string BeforeLine;
            public string AfterLine;

            public ModifiedLineEntry(string beforeLine, string afterLine)
            {
                BeforeLine = beforeLine;
                AfterLine = afterLine;
            }
        }

        private sealed class LocalDelta
        {
            public List<ModifiedLineEntry> ModifiedHitObjects { get; } = new List<ModifiedLineEntry>();
            public List<LineEntry> AddedHitObjects { get; } = new List<LineEntry>();
            public List<LineEntry> RemovedHitObjects { get; } = new List<LineEntry>();

            public List<ModifiedLineEntry> ModifiedTimingPoints { get; } = new List<ModifiedLineEntry>();
            public List<LineEntry> AddedTimingPoints { get; } = new List<LineEntry>();
            public List<LineEntry> RemovedTimingPoints { get; } = new List<LineEntry>();

            public List<(string Section, string Line)> AddedLines { get; } = new List<(string, string)>();
            public List<(string Section, string Line)> RemovedLines { get; } = new List<(string, string)>();
            public List<(string Section, string Key, string? OldLine, string? NewLine)> ChangedKeys { get; } = new List<(string, string, string?, string?)>();

            public bool IsEmpty =>
                ModifiedHitObjects.Count == 0
                && AddedHitObjects.Count == 0
                && RemovedHitObjects.Count == 0
                && ModifiedTimingPoints.Count == 0
                && AddedTimingPoints.Count == 0
                && RemovedTimingPoints.Count == 0
                && AddedLines.Count == 0
                && RemovedLines.Count == 0
                && ChangedKeys.Count == 0;
        }

        private sealed class OsuDocument
        {
            public List<string> HeaderLines { get; } = new List<string>();
            public List<string> SectionOrder { get; } = new List<string>();
            public Dictionary<string, List<string>> ListSections { get; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, Dictionary<string, string>> KeyValueSections { get; } = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<string>> KeyOrder { get; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
