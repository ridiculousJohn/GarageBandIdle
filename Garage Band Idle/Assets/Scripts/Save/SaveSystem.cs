using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace RidiculousGaming.GarageBandIdle.Save
{
    public enum LoadOutcome
    {
        LoadedPrimary,
        LoadedBackup,   // primary missing or corrupt; the previous save answered
        NoSave,         // fresh install - neither file exists
        Failed          // both files exist and neither deserializes
    }

    // Serializes the ScopeState tree, nested as the scopes are - and nothing
    // else (design doc 12.10). Envelope: {schemaVersion, checksum, payload}
    // where payload is the tree as a STRING and the checksum is SHA-256 over
    // the schemaVersion plus that string verbatim - the version is BOUND, so a
    // corrupted version byte reads as corruption, never as a different schema -
    // and verification never depends on re-serialization canonicalization. No
    // grants, no derived values, no replay of actions.
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public static class SaveSystem
    {
        public const int CurrentSchemaVersion = 1;

        // Explicit per-version migrations: Migrations[n] upgrades a version-n
        // payload one step. Loading a version with no registered path - or one
        // NEWER than current - is refused outright, never best-effort parsed.
        private static readonly Dictionary<int, Func<JObject, JObject>> Migrations = new();

        // One node per scope: identity, the re-stamped-not-cleared timestamp
        // (chapters only), the lifetime totals a reset leaves standing, and the
        // mutable payload (design doc 12.3). The payload stays a raw token here
        // and is read against the type the scope's position in the definition
        // tree dictates - a save never names its own payload type.
        private class SaveNode
        {
            public string scopeId;
            public DateTime lastActiveUtc;
            public Dictionary<string, BigNumber> lifetimeTotals;    // null when the file carries no such block
            public JObject facts;
            public List<SaveNode> children = new();
        }

        private static JsonSerializerSettings MakeSettings() => new()
        {
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            Converters = { new BigNumberConverter() },
        };

        // ---- serialization ----

        public static string Serialize(RootScopeState root)
        {
            var payload = JsonConvert.SerializeObject(ToNode(root), MakeSettings());
            var envelope = new JObject
            {
                ["schemaVersion"] = CurrentSchemaVersion,
                ["checksum"] = EnvelopeChecksum(CurrentSchemaVersion, payload),
                ["payload"] = payload,
            };
            return envelope.ToString(Formatting.None);
        }

        // The checksum binds the version AND the payload: a corrupted version
        // byte must read as corruption (fall back to backup), never as "newer
        // build" or a wrong migration route.
        private static string EnvelopeChecksum(int version, string payload) =>
            ChecksumOf(version + "\n" + payload);

        private static SaveNode ToNode(ScopeState state)
        {
            var node = new SaveNode
            {
                scopeId = state.ScopeId,
                lastActiveUtc = state is ChapterScopeState chapter ? chapter.lastActiveUtc : default,
                lifetimeTotals = state.lifetimeTotals,
                facts = JObject.FromObject(state.facts, JsonSerializer.Create(MakeSettings())),
            };
            // The song list sits on every payload, but only root keeps songs
            // (the Discography, design doc 7), so only root's list is written.
            if (state.Parent != null)
                node.facts.Remove("songs");
            foreach (var child in state.Children)
                node.children.Add(ToNode(child));
            return node;
        }

        // ---- deserialization ----

        // Builds a fresh tree from the definitions and applies the saved facts
        // onto it. Unknown ids from removed content are dropped with a warning;
        // content added since the save starts fresh. False on any structural
        // failure - malformed json, checksum mismatch, unmigratable version.
        //
        // The tree comes from the composed PAIR and never the bare root asset:
        // root's serialized child list is empty by contract (12.14.5), so a
        // tree built from it alone would read every saved chapter as removed
        // content and drop it - while reporting a successful load.
        public static bool TryDeserialize(string json, ComposedContent content, out RootScopeState root)
        {
            root = null;
            var rootDefinition = content.Root;
            if (rootDefinition == null)
                throw new ArgumentNullException(nameof(content), "SaveSystem: loading requires the content tree.");

            SaveNode rootNode;
            try
            {
                var envelope = JObject.Parse(json);
                var version = envelope.Value<int?>("schemaVersion") ?? -1;
                var payloadString = envelope.Value<string>("payload");
                var checksum = envelope.Value<string>("checksum");
                if (payloadString == null || checksum != EnvelopeChecksum(version, payloadString))
                {
                    Debug.LogWarning("SaveSystem: checksum mismatch - save rejected.");
                    return false;
                }

                if (version > CurrentSchemaVersion)
                {
                    Debug.LogWarning($"SaveSystem: save is schema v{version}, newer than this build's v{CurrentSchemaVersion} - refused.");
                    return false;
                }

                var payload = JObject.Parse(payloadString);
                while (version < CurrentSchemaVersion)
                {
                    if (!Migrations.TryGetValue(version, out var migrate))
                    {
                        Debug.LogWarning($"SaveSystem: no migration registered from schema v{version} - refused, never best-effort parsed.");
                        return false;
                    }
                    payload = migrate(payload);
                    version++;
                }

                rootNode = payload.ToObject<SaveNode>(JsonSerializer.Create(MakeSettings()));
                if (rootNode == null || rootNode.scopeId != rootDefinition.Id)
                {
                    Debug.LogWarning("SaveSystem: payload root does not match the content tree's root - refused.");
                    return false;
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"SaveSystem: failed to read save - {e.Message}");
                root = null;
                return false;
            }

            // OUTSIDE the payload's catch. Build reads the CONTENT, not the
            // save: its failures are content faults (12.14.7), and answering
            // one with "try the backup" would load the backup against the same
            // broken content and report a corrupt save instead.
            root = ScopeState.Build(content);

            try
            {
                Apply(rootNode, root);
            }
            catch (Exception e)
            {
                // A payload fault again, so it keeps the primary/backup
                // behavior the parse above has.
                Debug.LogWarning($"SaveSystem: failed to apply save - {e.Message}");
                root = null;
                return false;
            }
            return true;
        }

        private static void Apply(SaveNode node, ScopeState state)
        {
            if (node.facts != null)
            {
                PopulateFacts(node.facts, state);
                FilterToDeclared(state.facts, state);
                FilterTreeScopedFacts(state.facts, state);
            }
            ApplyLifetimeTotals(node, state);
            if (state is ChapterScopeState chapter)
                chapter.lastActiveUtc = node.lastActiveUtc;

            foreach (var childNode in node.children)
            {
                ScopeState childState = null;
                foreach (var child in state.Children)
                {
                    if (child.ScopeId == childNode.scopeId)
                    {
                        childState = child;
                        break;
                    }
                }
                if (childState == null)
                {
                    Debug.LogWarning($"SaveSystem: saved scope '{childNode.scopeId}' no longer exists - dropped.");
                    continue;
                }
                Apply(childNode, childState);
            }
            // A definition child with no saved node keeps its freshly built
            // state - content added since the save simply starts new.
        }

        // The lifetime totals sit beside the payload (12.3), so they arrive
        // beside the facts and take the same filter every declared-id family
        // takes: an undeclared key goes, and a negative one is tampering. Zero
        // is legal and kept - a currency nothing has earned yet still has a
        // lifetime total. A file carrying no block at all holds no better figure
        // than the earned total, so that is what seeds it.
        private static void ApplyLifetimeTotals(SaveNode node, ScopeState state)
        {
            var definition = state.Definition;
            if (node.lifetimeTotals == null)
            {
                foreach (var currencyId in definition.currencyIds)
                    state.lifetimeTotals[currencyId] = state.earnedTotals[currencyId];
                return;
            }
            foreach (var pair in node.lifetimeTotals)
            {
                if (!definition.DeclaresCurrency(pair.Key))
                    Debug.LogWarning($"SaveSystem: lifetime total '{pair.Key}' is not declared by scope '{definition.Id}' - dropped.");
                else if (pair.Value < BigNumber.Zero)
                    Debug.LogWarning($"SaveSystem: lifetime total '{pair.Key}' is {pair.Value} - dropped.");
                else
                    state.lifetimeTotals[pair.Key] = pair.Value;
            }
        }

        // Fills the payload the node already holds, whose type its own definition
        // chose - so the save never names a type and a root file cannot carry an
        // event record, because RootFacts has nowhere to put one. Json.NET reuses
        // the existing collections, so a declared currency the save omits keeps
        // the zero seeded when the tree was built.
        private static void PopulateFacts(JObject token, ScopeState state)
        {
            var serializer = JsonSerializer.Create(MakeSettings());
            using var reader = token.CreateReader();
            serializer.Populate(reader, state.facts);
        }

        // Tree-scoped facts carry reach rules, not just id existence (12.3): the
        // roadie allocation is keyed by root's direct children (the chapters),
        // and the recorded current chapter must be one of them. Placement itself
        // needs no check: the payload types make a root fact on a tier
        // unrepresentable.
        private static void FilterTreeScopedFacts(ScopeFacts facts, ScopeState state)
        {
            // The recorded current chapter must still be authored: boot
            // auto-enters it, and a stale id would strand the launch. Cleared,
            // not remapped - a fresh chapter select is the honest recovery.
            if (facts is RootFacts recorded && !string.IsNullOrEmpty(recorded.currentChapterId))
            {
                var authored = false;
                foreach (var child in state.Children)
                {
                    if (child.ScopeId == recorded.currentChapterId)
                    {
                        authored = true;
                        break;
                    }
                }
                if (!authored)
                {
                    Debug.LogWarning($"SaveSystem: current chapter '{recorded.currentChapterId}' is not a chapter this content authors - cleared.");
                    recorded.currentChapterId = null;
                }
            }

            if (facts is RootFacts rootFacts && rootFacts.roadieAllocation.Count > 0)
            {
                List<string> invalid = null;
                foreach (var key in rootFacts.roadieAllocation.Keys)
                {
                    var isChapterId = false;
                    foreach (var child in state.Children)
                    {
                        if (child.ScopeId == key)
                        {
                            isChapterId = true;
                            break;
                        }
                    }
                    // A nonpositive stationing is not an allocation.
                    if (!isChapterId)
                        Debug.LogWarning($"SaveSystem: roadie allocation key '{key}' is not a chapter - dropped.");
                    else if (rootFacts.roadieAllocation[key] <= 0)
                        Debug.LogWarning($"SaveSystem: roadie allocation for '{key}' is {rootFacts.roadieAllocation[key]} - dropped.");
                    else
                        continue;
                    (invalid ??= new List<string>()).Add(key);
                }
                if (invalid != null)
                {
                    foreach (var key in invalid)
                        rootFacts.roadieAllocation.Remove(key);
                }
            }

        }

        // Unknown ids from removed content are dropped with a warning (12.10).
        // Filtered here: the families a scope DECLARES (currencies, flags,
        // triggers, generators, upgrades) plus the modifier stacks and the timed
        // records, whose ids name declared content too - a modifier is declared
        // on a scope, and a stack's or a record's id resolves by walking outward
        // from the scope holding it.
        // Bar facts come through here too: a bar's home is its GROUP's home,
        // so a scope's own groups are the whole question. The roadie allocation
        // and the recorded current chapter validate against the tree instead
        // (above). Event ids gain their filters WITH their definition families -
        // the same incremental contract as the validation pass. A song names no
        // definition, so its filter is the entry's own shape (below).
        private static void FilterToDeclared(ScopeFacts facts, ScopeState state)
        {
            var definition = state.Definition;
            DropUndeclaredKeys(facts.balances, definition, "balance");
            DropUndeclaredKeys(facts.earnedTotals, definition, "earned total");
            facts.flags.RemoveWhere(flagId =>
            {
                if (definition.DeclaresFlag(flagId))
                    return false;
                Debug.LogWarning($"SaveSystem: flag '{flagId}' is not declared by scope '{definition.Id}' - dropped.");
                return true;
            });

            // An entitlement is declared on root exactly as a flag is declared
            // on its home (12.3), so a store product dropped from root.json
            // goes the way every other unknown id goes (12.10).
            if (facts is RootFacts entitlementFacts && definition is RootDefinition entitlementRoot)
                entitlementFacts.entitlements.RemoveWhere(id =>
                {
                    if (entitlementRoot.DeclaresEntitlement(id))
                        return false;
                    Debug.LogWarning($"SaveSystem: entitlement '{id}' is not declared by root - dropped.");
                    return true;
                });
            facts.firedTriggers.RemoveWhere(triggerId =>
            {
                foreach (var trigger in definition.triggers)
                {
                    if (trigger != null && trigger.Id == triggerId)
                        return false;
                }
                Debug.LogWarning($"SaveSystem: trigger latch '{triggerId}' is not declared by scope '{definition.Id}' - dropped.");
                return true;
            });
            facts.purchasedUpgrades.RemoveWhere(upgradeId =>
            {
                foreach (var upgrade in definition.upgrades)
                {
                    if (upgrade != null && upgrade.Id == upgradeId)
                        return false;
                }
                Debug.LogWarning($"SaveSystem: upgrade latch '{upgradeId}' is not declared by scope '{definition.Id}' - dropped.");
                return true;
            });
            FilterUpgradeLevels(facts, definition);

            // An owned count is positive or absent: zero already reads as absent,
            // and a negative one would buy the next unit at a discount.
            List<string> staleCounts = null;
            foreach (var pair in facts.generatorCounts)
            {
                var declared = false;
                foreach (var generator in definition.generators)
                {
                    if (generator != null && generator.Id == pair.Key)
                    {
                        declared = true;
                        break;
                    }
                }
                if (!declared)
                    Debug.LogWarning($"SaveSystem: generator count '{pair.Key}' is not declared by scope '{definition.Id}' - dropped.");
                else if (pair.Value <= 0)
                    Debug.LogWarning($"SaveSystem: generator count '{pair.Key}' is {pair.Value} - dropped.");
                else
                    continue;
                (staleCounts ??= new List<string>()).Add(pair.Key);
            }
            if (staleCounts != null)
            {
                foreach (var key in staleCounts)
                    facts.generatorCounts.Remove(key);
            }

            // A granted count is the same fact in the other half (12.2), so it
            // takes the same rule: zero already reads as absent, and a negative
            // one is tampering.
            List<string> staleGranted = null;
            foreach (var pair in facts.grantedCounts)
            {
                var declared = false;
                foreach (var generator in definition.generators)
                {
                    if (generator != null && generator.Id == pair.Key)
                    {
                        declared = true;
                        break;
                    }
                }
                if (!declared)
                    Debug.LogWarning($"SaveSystem: granted count '{pair.Key}' is not declared by scope '{definition.Id}' - dropped.");
                else if (pair.Value <= BigNumber.Zero)
                    Debug.LogWarning($"SaveSystem: granted count '{pair.Key}' is {pair.Value} - dropped.");
                else
                    continue;
                (staleGranted ??= new List<string>()).Add(pair.Key);
            }
            if (staleGranted != null)
            {
                foreach (var key in staleGranted)
                    facts.grantedCounts.Remove(key);
            }

            // Progress is uncapped by design - overfill is allowed and
            // readable (12.7) - so the only illegal value is a negative one.
            List<string> staleProgress = null;
            foreach (var pair in facts.barProgress)
            {
                if (FindBar(definition, pair.Key) == null)
                    Debug.LogWarning($"SaveSystem: bar progress '{pair.Key}' is not declared by scope '{definition.Id}' - dropped.");
                else if (pair.Value < BigNumber.Zero)
                    Debug.LogWarning($"SaveSystem: bar progress '{pair.Key}' is {pair.Value} - dropped.");
                else
                    continue;
                (staleProgress ??= new List<string>()).Add(pair.Key);
            }
            if (staleProgress != null)
            {
                foreach (var key in staleProgress)
                    facts.barProgress.Remove(key);
            }

            // A fill count is a REPEATING bar's fact and nothing else's: a
            // non-repeating bar never acquires one, so a count on disk naming one
            // is tampering or a stale write. Zero already reads as absent.
            List<string> staleFills = null;
            foreach (var pair in facts.fillCounts)
            {
                var bar = FindBar(definition, pair.Key);
                if (bar == null)
                    Debug.LogWarning($"SaveSystem: fill count '{pair.Key}' is not declared by scope '{definition.Id}' - dropped.");
                else if (bar.repeatWhen == null)
                    Debug.LogWarning($"SaveSystem: fill count '{pair.Key}' names a bar that completes once, which acquires none - dropped.");
                else if (pair.Value <= BigNumber.Zero)
                    Debug.LogWarning($"SaveSystem: fill count '{pair.Key}' is {pair.Value} - dropped.");
                else
                    continue;
                (staleFills ??= new List<string>()).Add(pair.Key);
            }
            if (staleFills != null)
            {
                foreach (var key in staleFills)
                    facts.fillCounts.Remove(key);
            }

            // Membership is the player's fact, so it is filtered rather than
            // rebuilt: an unknown group goes, a member the group does not list
            // goes, and a set still over maxActive after that is CLEARED rather
            // than truncated - refusing a tampered set beats picking which
            // members survive, and the player simply chooses again.
            List<string> staleSelections = null;
            foreach (var pair in facts.activeMembers)
            {
                var group = FindGroup(definition, pair.Key);
                if (group == null)
                {
                    Debug.LogWarning($"SaveSystem: active-member set for group '{pair.Key}' is not declared by scope '{definition.Id}' - dropped.");
                    (staleSelections ??= new List<string>()).Add(pair.Key);
                    continue;
                }
                pair.Value.RemoveWhere(memberId =>
                {
                    foreach (var member in group.members)
                    {
                        if (member != null && member.Id == memberId)
                            return false;
                    }
                    Debug.LogWarning($"SaveSystem: active member '{memberId}' is not listed by group '{group.Id}' - dropped.");
                    return true;
                });
                if (pair.Value.Count > group.maxActive)
                {
                    Debug.LogWarning($"SaveSystem: group '{group.Id}' holds {pair.Value.Count} active members of at most {group.maxActive} - cleared.");
                    pair.Value.Clear();
                }
            }
            if (staleSelections != null)
            {
                foreach (var key in staleSelections)
                    facts.activeMembers.Remove(key);
            }

            // A stack is a count of a modifier declared at this scope or an
            // ancestor - the same walk the read does. A nonpositive count is not
            // a stack: RemoveModifier deletes the key at zero, so one on disk is
            // tampering or a stale write.
            List<string> staleStacks = null;
            foreach (var pair in facts.modifierStacks)
            {
                if (pair.Value <= 0)
                    Debug.LogWarning($"SaveSystem: modifier stack '{pair.Key}' has count {pair.Value} - dropped.");
                else if (!DeclaresModifierOnChain(state, pair.Key))
                    Debug.LogWarning($"SaveSystem: modifier '{pair.Key}' is not declared on the chain from '{state.ScopeId}' - dropped.");
                else
                    continue;
                (staleStacks ??= new List<string>()).Add(pair.Key);
            }
            if (staleStacks != null)
            {
                foreach (var key in staleStacks)
                    facts.modifierStacks.Remove(key);
            }

            // A timed record is a TIMER's value, so its id takes the flag's rule: the
            // same outward walk, against what the chain declares. An EXPIRED record is
            // KEPT: a dormant chapter's unpaid window still cuts its boundary at that
            // expiry, and removal belongs to the tick's end.
            facts.timedBuffs.RemoveAll(buff =>
            {
                if (buff != null && DeclaresTimerOnChain(state, buff.buffId))
                    return false;
                Debug.LogWarning($"SaveSystem: timed buff '{buff?.buffId}' is not a timer declared on the chain from '{state.ScopeId}' - dropped.");
                return true;
            });

            // Songs are the Discography, kept on root alone (design doc 7), so a
            // song on any other scope is a stale write. A song names no declared
            // content: on root it needs only an id and a name, the order on disk
            // is the order written, and a name past MaxNameLength is cut to it -
            // the hold a rename applies.
            facts.songs.RemoveAll(song =>
            {
                if (facts is not RootFacts)
                    Debug.LogWarning($"SaveSystem: song '{song?.songId}' is held by scope '{definition.Id}', and only root keeps songs - dropped.");
                else if (song == null || string.IsNullOrEmpty(song.songId))
                    Debug.LogWarning("SaveSystem: song with no id - dropped.");
                else if (string.IsNullOrEmpty(song.name))
                    Debug.LogWarning($"SaveSystem: song '{song.songId}' has no name - dropped.");
                else
                    return false;
                return true;
            });
            foreach (var song in facts.songs)
            {
                if (song.name.Length > SongEntry.MaxNameLength)
                    song.name = song.name.Substring(0, SongEntry.MaxNameLength);
            }

            // The event record is the interior payload's single field. A record
            // for an event this scope never declares is dropped, and a timer is
            // clamped into [0, timeLimitSeconds] - past the end reads as
            // expired, and an untimed event carries no remaining time at all.
            if (facts is InteriorFacts interiorFacts && interiorFacts.activeEvent != null)
            {
                var record = interiorFacts.activeEvent;
                Events.EventDefinition declared = null;
                if (definition is InteriorDefinition interior)
                {
                    foreach (var evt in interior.events)
                    {
                        if (evt != null && evt.Id == record.eventId)
                        {
                            declared = evt;
                            break;
                        }
                    }
                }
                if (declared == null)
                {
                    Debug.LogWarning($"SaveSystem: event record '{record.eventId}' is not declared by scope '{definition.Id}' - dropped.");
                    interiorFacts.activeEvent = null;
                }
                else
                {
                    record.remainingSeconds = Math.Clamp(record.remainingSeconds, 0, declared.timeLimitSeconds);
                }
            }
        }

        // A bar and a group are found in this scope's OWN declaration lists:
        // declaration is ownership, so the scope that declares one homes the
        // facts keyed by its id (12.3).
        private static Economy.BarDefinition FindBar(ScopeDefinition definition, string barId)
        {
            foreach (var bar in definition.bars)
            {
                if (bar != null && bar.Id == barId)
                    return bar;
            }
            return null;
        }

        // A levelled upgrade's owned level (design doc 4) takes the rule every
        // declared-id family takes, plus its own range: a level naming an
        // upgrade this scope does not declare, or one with no levels, goes; a
        // level below one goes, since zero already reads as absent; a level past
        // the last is clamped to the last, since the purchases it records were
        // made and only the content shrank under them. The latch then follows
        // the level, which is what it means for a levelled upgrade (level 1 and
        // above): a latch with no level is dropped, a level with no latch has
        // its latch restored.
        private static void FilterUpgradeLevels(ScopeFacts facts, ScopeDefinition definition)
        {
            List<string> staleLevels = null;
            List<KeyValuePair<string, int>> clamped = null;
            foreach (var pair in facts.upgradeLevels)
            {
                var upgrade = FindUpgrade(definition, pair.Key);
                if (upgrade == null)
                    Debug.LogWarning($"SaveSystem: upgrade level '{pair.Key}' is not declared by scope '{definition.Id}' - dropped.");
                else if (!upgrade.IsLevelled)
                    Debug.LogWarning($"SaveSystem: upgrade level '{pair.Key}' names an upgrade with no levels - dropped.");
                else if (pair.Value < 1)
                    Debug.LogWarning($"SaveSystem: upgrade level '{pair.Key}' is {pair.Value} - dropped.");
                else
                {
                    if (pair.Value > upgrade.levels.Count)
                    {
                        Debug.LogWarning($"SaveSystem: upgrade level '{pair.Key}' is {pair.Value} of {upgrade.levels.Count} - clamped to {upgrade.levels.Count}.");
                        (clamped ??= new List<KeyValuePair<string, int>>())
                            .Add(new KeyValuePair<string, int>(pair.Key, upgrade.levels.Count));
                    }
                    continue;
                }
                (staleLevels ??= new List<string>()).Add(pair.Key);
            }
            if (staleLevels != null)
            {
                foreach (var key in staleLevels)
                    facts.upgradeLevels.Remove(key);
            }
            if (clamped != null)
            {
                foreach (var pair in clamped)
                    facts.upgradeLevels[pair.Key] = pair.Value;
            }

            foreach (var upgrade in definition.upgrades)
            {
                if (upgrade == null || !upgrade.IsLevelled)
                    continue;
                var levelled = facts.upgradeLevels.ContainsKey(upgrade.Id);
                var latched = facts.purchasedUpgrades.Contains(upgrade.Id);
                if (latched && !levelled)
                {
                    Debug.LogWarning($"SaveSystem: upgrade latch '{upgrade.Id}' stands with no level - dropped.");
                    facts.purchasedUpgrades.Remove(upgrade.Id);
                }
                else if (levelled && !latched)
                {
                    Debug.LogWarning($"SaveSystem: upgrade level '{upgrade.Id}' stands with no latch - latch restored.");
                    facts.purchasedUpgrades.Add(upgrade.Id);
                }
            }
        }

        private static Economy.UpgradeDefinition FindUpgrade(ScopeDefinition definition, string upgradeId)
        {
            foreach (var upgrade in definition.upgrades)
            {
                if (upgrade != null && upgrade.Id == upgradeId)
                    return upgrade;
            }
            return null;
        }

        private static Economy.GroupDefinition FindGroup(ScopeDefinition definition, string groupId)
        {
            foreach (var group in definition.groups)
            {
                if (group != null && group.Id == groupId)
                    return group;
            }
            return null;
        }

        private static bool DeclaresTimerOnChain(ScopeState state, string timerId)
        {
            for (var node = state; node != null; node = node.Parent)
                if (node.Definition.DeclaresTimer(timerId))
                    return true;
            return false;
        }

        private static bool DeclaresModifierOnChain(ScopeState state, string modifierId)
        {
            for (var node = state; node != null; node = node.Parent)
                foreach (var modifier in node.Definition.modifiers)
                    if (modifier != null && modifier.Id == modifierId)
                        return true;
            return false;
        }

        private static void DropUndeclaredKeys(Dictionary<string, BigNumber> map, ScopeDefinition definition, string label)
        {
            List<string> undeclared = null;
            foreach (var key in map.Keys)
            {
                if (!definition.DeclaresCurrency(key))
                    (undeclared ??= new List<string>()).Add(key);
            }
            if (undeclared == null)
                return;
            foreach (var key in undeclared)
            {
                Debug.LogWarning($"SaveSystem: {label} '{key}' is not declared by scope '{definition.Id}' - dropped.");
                map.Remove(key);
            }
        }

        // A currency declared since the save was written gets its zero entries.


        // ---- files: atomic write with backup, load with fallback ----

        public static string BackupPath(string path) => path + ".bak";

        // Write temp, verify what actually hit the disk, then swap - keeping
        // the previous save as the backup the loader falls back to (12.10).
        // The backup only ever receives content that VERIFIES: a corrupt
        // primary (the recovery case) is deleted, never rotated over a good
        // backup - File.Replace would otherwise install it as the new .bak.
        public static void WriteAtomic(string path, RootScopeState root, ComposedContent content)
        {
            var json = Serialize(root);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);

            var readBack = File.ReadAllText(tmp);
            if (!VerifyEnvelope(readBack))
            {
                File.Delete(tmp);
                throw new IOException("SaveSystem: written save failed verification - previous save left untouched.");
            }

            if (FileLoadable(path, content))
            {
                File.Replace(tmp, path, BackupPath(path));
            }
            else if (File.Exists(path))
            {
                // Atomic replace with NO backup rotation: an unloadable primary
                // must never become the .bak, and delete-then-move would open a
                // crash window with no primary on disk at all.
                File.Replace(tmp, path, null);
            }
            else
            {
                File.Move(tmp, path);
            }
        }

        // NoSave is ONLY the genuinely-fresh case: both files affirmatively not
        // found. Any other read failure - permissions, invalid path, disk - is
        // Failed, because "couldn't read your save" must never be answered by
        // starting a new game. (File.Exists returns false for ALL of those, so
        // it decides nothing here.)
        public static LoadOutcome LoadFromDisk(string path, ComposedContent content, out RootScopeState root)
        {
            root = null;

            var primaryRead = TryRead(path, out var primaryJson);
            if (primaryRead == ReadResult.Ok && TryDeserialize(primaryJson, content, out root))
                return LoadOutcome.LoadedPrimary;

            var backupRead = TryRead(BackupPath(path), out var backupJson);
            if (backupRead == ReadResult.Ok && TryDeserialize(backupJson, content, out root))
            {
                Debug.LogWarning("SaveSystem: primary save unusable - loaded the backup.");
                return LoadOutcome.LoadedBackup;
            }

            return primaryRead == ReadResult.NotFound && backupRead == ReadResult.NotFound
                ? LoadOutcome.NoSave
                : LoadOutcome.Failed;
        }

        private enum ReadResult { Ok, NotFound, Error }

        // Tri-state read: "the file is not there" and "the file cannot be read"
        // are different answers, and only the first may ever mean fresh install.
        private static ReadResult TryRead(string path, out string json)
        {
            json = null;
            try
            {
                json = File.ReadAllText(path);
                return ReadResult.Ok;
            }
            catch (FileNotFoundException)
            {
                return ReadResult.NotFound;
            }
            catch (DirectoryNotFoundException)
            {
                return ReadResult.NotFound;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"SaveSystem: could not read '{path}' - {e.Message}");
                return ReadResult.Error;
            }
        }

        private static bool TryLoadFile(string path, ComposedContent content, out RootScopeState root)
        {
            root = null;
            return TryRead(path, out var json) == ReadResult.Ok && TryDeserialize(json, content, out root);
        }

        // Backup eligibility equals LOADABILITY, not just envelope integrity: a
        // checksum-valid but unusable primary (newer schema, missing migration,
        // wrong root, malformed payload) must never rotate over the known-good
        // backup. Verifying a bad file emits its diagnostics - honest tracing.
        private static bool FileLoadable(string path, ComposedContent content) =>
            TryLoadFile(path, content, out _);

        // Structural check only - parse and checksum, no tree application. Used
        // to verify a write before it replaces the previous save.
        private static bool VerifyEnvelope(string json)
        {
            try
            {
                var envelope = JObject.Parse(json);
                var version = envelope.Value<int?>("schemaVersion") ?? -1;
                var payload = envelope.Value<string>("payload");
                return payload != null && envelope.Value<string>("checksum") == EnvelopeChecksum(version, payload);
            }
            catch
            {
                return false;
            }
        }

        private static string ChecksumOf(string payload)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
            var builder = new StringBuilder(hash.Length * 2);
            foreach (var b in hash)
                builder.Append(b.ToString("x2"));
            return builder.ToString();
        }

        // BigNumber persists as its exact parts - a string round-trip through
        // double would destroy every value past 1e308. A bare integer is a
        // count in its integer form - the form fillCounts takes in a save
        // whose counts were ints - and reads as its value, so such a save
        // loads with the same counts and the schema version stays put.
        private class BigNumberConverter : JsonConverter<BigNumber>
        {
            public override void WriteJson(JsonWriter writer, BigNumber value, JsonSerializer serializer)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("m");
                writer.WriteValue(value.Mantissa);
                writer.WritePropertyName("e");
                writer.WriteValue(value.Exponent);
                writer.WriteEndObject();
            }

            public override BigNumber ReadJson(JsonReader reader, Type objectType, BigNumber existingValue,
                bool hasExistingValue, JsonSerializer serializer)
            {
                if (reader.TokenType == JsonToken.Integer)
                    return Convert.ToInt64(reader.Value, System.Globalization.CultureInfo.InvariantCulture);
                var obj = JObject.Load(reader);
                return BigNumber.FromMantissaExponent(obj.Value<double>("m"), obj.Value<long>("e"));
            }
        }
    }
}
