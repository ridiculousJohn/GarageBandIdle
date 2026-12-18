using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;
using RidiculousGaming.GarageBandIdle.Economy;
using RidiculousGaming.GarageBandIdle.Events;
using RidiculousGaming.GarageBandIdle.Story;
using RidiculousGaming.GarageBandIdle.UI;

namespace RidiculousGaming.GarageBandIdle.Editor
{
    // The authoring importer (design doc 12.14.5): JSON documents in,
    // ScriptableObject assets out, wired into the scope tree by direct
    // reference because a declaration IS a reference and there are no labels to
    // assign beyond the roster's one.
    //
    // The contract is preflight the UNION, write the union, never half. Every
    // command parses, resolves, and composes EVERY document into transient
    // instances and validates that one assembly; only a clean assembly earns
    // the persistent writes. All-transient is load-bearing: mixing a transient
    // document with persisted neighbours would put two generations of one
    // declaration in one tree, and identity-based ownership rightly refuses to
    // call those the same asset.
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
    public static class ChapterJsonImporter
    {
        public const string ContentPath = "Assets/Content";
        public const string AssetRootPath = "Assets/ScriptableObjects";
        public const string GroupName = "Content";

        // Where an upgrade's authored `icon` stem names its PNG (12.11).
        public const string IconPath = "Assets/UI/Icons";

        // Ids become path segments, so the grammar is what keeps separators,
        // "..", and case-games out of the filesystem. \z, not $: $ also matches
        // before a final newline, and "cash\n" is a legal JSON string.
        private static readonly Regex IdGrammar = new(@"\A[a-z0-9_]+\z", RegexOptions.Compiled);

        // The grammar alone does not keep RESERVED names out: Windows refuses
        // these as filenames even with an extension, so `aux.asset` passes every
        // check and then fails at CreateAsset, mid-write, after earlier assets
        // were already mutated.
        private static readonly HashSet<string> ReservedSegments = new()
        {
            "con", "prn", "aux", "nul",
            "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
            "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
        };

        internal class Options
        {
            public string ContentDirectory = ContentPath;
            public string AssetRoot = AssetRootPath;
            public string GroupName = ChapterJsonImporter.GroupName;
            public string RegistryPath = "Assets/Settings/ModuleRegistry.asset";
        }

        [MenuItem("Garage Band Idle/Import Content")]
        public static void ImportMenuItem()
        {
            try
            {
                ImportAll();
                Debug.Log("Content import: done.");
            }
            catch (ContentImportException e) when (!e.AssetsMutated)
            {
                Debug.LogError($"Content import FAILED in preflight - assets left untouched. {e.Message}");
            }
            catch (Exception e)
            {
                // Everything past the first write: the addressables pass, the
                // orphan report, the post-write validation. Assets HAVE changed
                // by then, and saying otherwise hides a half-written tree.
                Debug.LogError($"Content import FAILED after writing began - the assets on disk may be partially updated. {e.Message}");
            }
        }

        // The -executeMethod entry point and the menu item's body. It THROWS on
        // any preflight failure and on a post-write report with ERRORS, so the
        // batchmode process exits nonzero: an import that aborted by logging
        // would leave yesterday's assets testing green. A person is watching
        // here, so this is where the findings PRINT - the import itself only
        // returns them or refuses with them.
        public static void ImportAll()
        {
            try
            {
                Import(new Options()).LogAll();
            }
            catch (ContentImportException e)
            {
                e.Report?.LogAll();
                throw;
            }
        }

        // Answers the written content's validation report, warnings included;
        // a refusal carries its report on the exception. Prints nothing.
        internal static ValidationReport Import(Options options)
        {
            var documents = ParseAll(options.ContentDirectory);
            if (documents.Count == 0)
                throw new ContentImportException($"no JSON documents under '{options.ContentDirectory}'.");

            // ---- preflight: the whole union, all transient ----
            // The build is created HERE and filled in place: an abort inside
            // BuildUnion - unknown kind, duplicate id, unresolved reference -
            // still leaves every instance it made reachable by the cleanup.
            var transient = new Build();
            try
            {
                BuildUnion(transient, documents, options, (type, _) => (Definition)ScriptableObject.CreateInstance(type));
                LintPaths(transient, options);
                var preflight = ContentValidator.Validate(transient.Content);
                if (preflight.HasErrors)
                    throw new ContentImportException(
                        "content validation failed on the assembled documents - nothing was written (12.12).",
                        preflight);
                var widgets = ModuleWidgetFactory.Validate(transient.Content,
                    AssetDatabase.LoadAssetAtPath<ModuleRegistry>(options.RegistryPath));
                if (widgets.HasErrors)
                    throw new ContentImportException(
                        "widget registry validation failed - nothing was written.", widgets);
            }
            finally
            {
                // Native objects: without this, repeated imports and the
                // importer tests accumulate them until a domain reload.
                foreach (var definition in transient.Created)
                    UnityEngine.Object.DestroyImmediate(definition);
            }

            // ---- the writes ----
            // The first write is a PHASE boundary, not a property of any one
            // throw: everything Write does can leave assets changed, so every
            // failure out of it is re-raised as mutating rather than each site
            // remembering to say so. A caller reporting "nothing was written"
            // has to be right about that, and a step added inside Write
            // inherits the answer.
            try
            {
                return Write(documents, options);
            }
            catch (Exception e)
            {
                if (e is ContentImportException marked && marked.AssetsMutated)
                    throw;
                throw new ContentImportException(e.Message, true, e);
            }
        }

        // Everything that can change what is on disk, in one place: this
        // method's body IS the mutating phase the caller's catch marks.
        private static ValidationReport Write(List<Document> documents, Options options)
        {
            // The same build as the preflight, against persisted assets.
            var written = new Build();
            BuildUnion(written, documents, options, (type, path) => LoadOrCreate(type, path));
            // Every asset was mutated in place, and Unity serializes only what
            // is dirty - without this the wiring lives in memory until the
            // domain reloads over it, and the files on disk stay empty.
            foreach (var definition in written.Created)
            {
                AssignStableReferenceIds(definition, written.Paths[definition]);
                EditorUtility.SetDirty(definition);
            }
            AssetDatabase.SaveAssets();

            AssignAddressables(written, options);
            ReportOrphans(written, options);

            // Re-read every file, so the pass below judges what is ON DISK
            // rather than the instances just wired in memory - LoadAssetAtPath
            // hands back the live object either way, and a write that never
            // reached the file would otherwise validate clean.
            foreach (var path in written.Paths.Values)
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);

            // What boot will load, composed through the same seam. The preflight
            // already gated the writes, so this disagreeing means the writer is
            // broken - exactly worth failing on.
            var loaded = LoadPersisted(options);
            var report = ContentValidator.Validate(loaded);
            if (report.HasErrors)
                throw new ContentImportException(
                    "the WRITTEN content fails validation - the writer disagreed with the preflight (12.14.5).",
                    report, true);
            var widgets = ModuleWidgetFactory.Validate(loaded,
                AssetDatabase.LoadAssetAtPath<ModuleRegistry>(options.RegistryPath));
            if (widgets.HasErrors)
                throw new ContentImportException("the WRITTEN content fails widget registry validation.", widgets, true);
            return report;
        }

        // ---- parsing ----

        private class Document
        {
            public string Path;
            public ScopeDto Dto;
            public string Id => Dto.id;
        }

        private static JsonSerializerSettings Settings() => new()
        {
            // The typo guard the old importer hand-rolled: `amount` where a
            // condition wants `value`, and every misspelling, is an abort.
            MissingMemberHandling = MissingMemberHandling.Error,
            // One source of "absent": an explicit null behaves as omitted.
            NullValueHandling = NullValueHandling.Ignore,
            Converters =
            {
                new KindConverter<ConditionDto>(KindRegistry.Conditions, "condition"),
                new KindConverter<ActionDto>(KindRegistry.Actions, "action"),
                new KindConverter<PayoutFormulaDto>(KindRegistry.PayoutFormulas, "payout formula"),
                new KindConverter<MultiplierFormulaDto>(KindRegistry.MultiplierFormulas, "multiplier formula"),
                new BigNumberConverter(),
                new StrictEnumConverter(),
            },
        };

        private static List<Document> ParseAll(string directory)
        {
            var documents = new List<Document>();
            if (!Directory.Exists(directory))
                return documents;
            foreach (var path in Directory.GetFiles(directory, "*.json").OrderBy(p => p, StringComparer.Ordinal))
            {
                ScopeDto dto;
                try
                {
                    dto = JsonConvert.DeserializeObject<ScopeDto>(File.ReadAllText(path), Settings());
                }
                catch (ContentImportException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    throw new ContentImportException($"{Path.GetFileName(path)}: {e.Message}");
                }
                if (dto == null)
                    throw new ContentImportException($"{Path.GetFileName(path)}: empty document.");
                documents.Add(new Document { Path = path, Dto = dto });
            }
            return documents;
        }

        // ---- the build ----

        // How a definition instance is obtained. The preflight makes transient
        // ones; the write pass loads or creates the asset at its stable path,
        // so GUIDs survive and every direct reference stays intact.
        private delegate Definition Materialize(Type type, string assetPath);

        private class Build
        {
            public ComposedContent Content;
            public readonly List<Definition> Created = new();
            public readonly Dictionary<Definition, string> Paths = new();
            public readonly Dictionary<ScopeDefinition, ScopeDefinition> Parents = new();
            public readonly Dictionary<ScopeDefinition, Dictionary<string, Definition>> Declared = new();
            public readonly Dictionary<string, ScopeDefinition> ScopesById = new();
            public readonly List<ChapterDefinition> Chapters = new();
            // The instance each DTO produced, so the wiring pass finds it
            // without threading a second map through every call.
            public readonly Dictionary<object, Definition> Built = new();
            public RootDefinition Root;
        }

        private static void BuildUnion(Build build, List<Document> documents, Options options, Materialize materialize)
        {
            // Pass one: materialize every scope and every declaration, and index
            // what each scope declares. The index is the outward walk's input -
            // per scope, never a catalogue.
            foreach (var document in documents)
                MaterializeScope(build, document.Dto, null, document, options, materialize);

            if (build.Root == null)
                throw new ContentImportException("no document declares a RootDefinition - the root document is required.");
            build.Content = ComposedContent.Compose(build.Root, build.Chapters);

            // Pass two: wire every list and reference, now that everything the
            // references can name exists.
            foreach (var document in documents)
                WireScope(build, document.Dto);

            LintChainIds(build);
        }

        private static void MaterializeScope(Build build, ScopeDto dto, ScopeDefinition parent,
                                             Document document, Options options, Materialize materialize)
        {
            if (!KindRegistry.Scopes.TryGetValue(dto.type ?? string.Empty, out var scopeType))
                throw new ContentImportException(
                    $"{Path.GetFileName(document.Path)}: '{dto.type}' is not a scope kind ({string.Join(", ", KindRegistry.Scopes.Keys)}).");
            RequireId(dto.id, "scope");

            var isRoot = scopeType == typeof(RootDefinition);
            if (isRoot && parent != null)
                throw new ContentImportException($"scope '{dto.id}' is a root declared as a child (12.3).");
            // A document is the root document or one chapter's (12.14.5), so a
            // tier at the top has no chain to resolve outward along.
            if (parent == null && !isRoot && scopeType != typeof(ChapterDefinition))
                throw new ContentImportException(
                    $"document '{Path.GetFileName(document.Path)}' declares a {dto.type} at the top; a document is the root or a chapter (12.14.5).");

            var scope = (ScopeDefinition)materialize(scopeType, ScopeAssetPath(options, document.Id, dto.id));
            // A scope block authors no description: nothing renders a row for a
            // scope, so the ScopeDto carries no key to copy (12.11).
            Init(build, scope, dto.id, dto.displayName, null, dto.tags,
                 ScopeAssetPath(options, document.Id, dto.id));
            if (build.ScopesById.ContainsKey(dto.id))
                throw new ContentImportException($"two scopes share the id '{dto.id}'; scope ids are tree-wide unique (12.3).");
            build.ScopesById[dto.id] = scope;
            build.Declared[scope] = new Dictionary<string, Definition>();
            if (parent != null)
                build.Parents[scope] = parent;

            if (isRoot)
            {
                if (build.Root != null)
                    throw new ContentImportException("two documents declare a root scope; there is exactly one (12.3).");
                build.Root = (RootDefinition)scope;
            }
            else if (parent == null)
            {
                build.Chapters.Add((ChapterDefinition)scope);
            }

            // Root's serialized child list stays EMPTY by contract (12.14.5) -
            // the chapter DOCUMENTS are the roster. Caught here rather than at
            // Compose, which runs before the wiring that would populate the list
            // and would therefore see an empty one and pass.
            if (isRoot && dto.children.Count > 0)
                throw new ContentImportException(
                    $"the root document authors {dto.children.Count} children; a chapter is its own document, and the label is the roster (12.14.5).");

            if (scope is not InteriorDefinition)
            {
                if (dto.rung != null)
                    throw new ContentImportException($"scope '{dto.id}' authors a rung; only an interior scope has one (12.3).");
                if (dto.events.Count > 0)
                    throw new ContentImportException($"scope '{dto.id}' authors events; root cannot host one (12.3, 12.8).");
            }

            if (!isRoot && dto.entitlements.Count > 0)
                throw new ContentImportException(
                    $"scope '{dto.id}' authors entitlements; only the root declares store products (12.3).");

            if (!isRoot && dto.encoreAdReward.Count > 0)
                throw new ContentImportException(
                    $"scope '{dto.id}' authors encoreAdReward; only the root pays the Encore ad (section 9).");

            // The key is real on every scope block, so a root or a tier
            // authoring one names itself in the error rather than reading as a
            // misspelling - the rung-on-root rule's shape (12.11).
            if (scope is not ChapterDefinition && dto.sections.Count > 0)
                throw new ContentImportException($"scope '{dto.id}' authors sections; only a chapter has a screen (12.11).");

            // The same rule for the other chapter-only block: a beat tells a
            // chapter boundary, so only a chapter declares one (section 10).
            if (scope is not ChapterDefinition && dto.storyBeats.Count > 0)
                throw new ContentImportException($"scope '{dto.id}' authors story beats; only a chapter declares them (section 10).");

            if (scope is not ChapterDefinition && dto.unlock != null)
                throw new ContentImportException($"scope '{dto.id}' authors an unlock condition; only a chapter has a chapter unlock gate.");

            foreach (var currency in dto.currencies)
                Declare<CurrencyDefinition>(build, scope, currency, document, options, materialize);
            foreach (var producer in dto.producers)
                Declare<ProducerDefinition>(build, scope, producer, document, options, materialize);
            foreach (var generator in dto.generators)
                Declare<GeneratorDefinition>(build, scope, generator, document, options, materialize);
            foreach (var upgrade in dto.upgrades)
                Declare<UpgradeDefinition>(build, scope, upgrade, document, options, materialize);
            foreach (var modifier in dto.modifiers)
                Declare<ModifierDefinition>(build, scope, modifier, document, options, materialize);
            foreach (var trigger in dto.triggers)
                Declare<TriggerDefinition>(build, scope, trigger, document, options, materialize);
            foreach (var evt in dto.events)
                Declare<EventDefinition>(build, scope, evt, document, options, materialize);
            foreach (var beat in dto.storyBeats)
                Declare<StoryBeatDefinition>(build, scope, beat, document, options, materialize);
            foreach (var bar in dto.bars)
                Declare<BarDefinition>(build, scope, bar, document, options, materialize);
            foreach (var group in dto.groups)
                Declare<GroupDefinition>(build, scope, group, document, options, materialize);

            foreach (var child in dto.children)
                MaterializeScope(build, child, scope, document, options, materialize);
        }

        private static void Declare<T>(Build build, ScopeDefinition scope, DefinitionDto dto,
                                       Document document, Options options, Materialize materialize)
            where T : Definition
        {
            RequireId(dto.id, typeof(T).Name);
            var path = AssetPath(options, document.Id, FamilyOf(typeof(T)), dto.id);
            var definition = (T)materialize(typeof(T), path);
            Init(build, definition, dto.id, dto.displayName, dto.description, dto.tags, path);
            var declared = build.Declared[scope];
            if (declared.ContainsKey(dto.id))
                throw new ContentImportException($"scope '{scope.Id}' declares '{dto.id}' twice.");
            declared[dto.id] = definition;
            build.Built[dto] = definition;
        }

        private static void Init(Build build, Definition definition, string id, string displayName,
                                 string description, List<string> tags, string path)
        {
            definition.EditorInit(id, tags == null ? Array.Empty<string>() : tags.ToArray());
            // Not identity, so it is a plain field assign rather than part of
            // EditorInit: the pass decides which families require one (12.11).
            definition.displayName = displayName;
            // Optional on every family, so nothing judges it and an absent one
            // is the empty text the row hides (12.11).
            definition.description = description;
            build.Created.Add(definition);
            build.Paths[definition] = path;
        }

        private static void RequireId(string id, string what)
        {
            if (string.IsNullOrEmpty(id) || !IdGrammar.IsMatch(id))
                throw new ContentImportException(
                    $"{what} id '{id}' is outside the id grammar [a-z0-9_]+ - ids become path segments (12.14.5).");
            if (ReservedSegments.Contains(id))
                throw new ContentImportException(
                    $"{what} id '{id}' is a reserved device name on Windows, which no file may carry even with an extension.");
        }

        // ---- wiring ----

        private static void WireScope(Build build, ScopeDto dto)
        {
            var scope = build.ScopesById[dto.id];
            scope.children.Clear();
            scope.declaredCurrencies.Clear();
            scope.declaredFlags.Clear();
            scope.declaredTimers.Clear();
            scope.declaredTags.Clear();
            scope.producers.Clear();
            scope.generators.Clear();
            scope.upgrades.Clear();
            scope.modifiers.Clear();
            scope.permanentModifiers.Clear();
            scope.bars.Clear();
            scope.groups.Clear();
            scope.triggers.Clear();

            scope.declaredFlags.AddRange(dto.flags);
            scope.declaredTimers.AddRange(dto.timers);
            scope.declaredTags.AddRange(dto.declaredTags);
            // Root's alone, so the wiring is typed rather than cleared with the
            // lists every scope carries (12.3).
            if (scope is RootDefinition rootDefinition)
            {
                rootDefinition.entitlements.Clear();
                rootDefinition.entitlements.AddRange(dto.entitlements);
                rootDefinition.encoreAdReward = dto.encoreAdReward.Select(a => BuildAction(build, scope, a)).ToList();
            }

            foreach (var currencyDto in dto.currencies)
            {
                var currency = (CurrencyDefinition)build.Built[currencyDto];
                // The gate is judged at the currency's own home, which is the
                // scope declaring it - so it resolves from here, like every
                // other reference on this block.
                currency.activeWhen = BuildCondition(build, scope, currencyDto.activeWhen);
                scope.declaredCurrencies.Add(currency);
            }

            foreach (var producerDto in dto.producers)
            {
                var producer = (ProducerDefinition)build.Built[producerDto];
                producer.produces = producerDto.produces.Select(e => Entry(build, scope, e)).ToList();
                scope.producers.Add(producer);
            }

            foreach (var generatorDto in dto.generators)
            {
                var generator = (GeneratorDefinition)build.Built[generatorDto];
                generator.availableWhen = BuildCondition(build, scope, generatorDto.availableWhen);
                generator.costCurrency = Resolve<CurrencyDefinition>(build, scope, generatorDto.costCurrency, "costCurrency");
                generator.baseCost = generatorDto.baseCost;
                generator.growth = generatorDto.growth;
                generator.produces = generatorDto.produces.Select(e => Entry(build, scope, e)).ToList();
                generator.thresholds = generatorDto.thresholds
                    .Select(t => Threshold(build, scope, generator, t)).ToList();
                if (generator.costCurrency == null || generator.baseCost <= BigNumber.Zero
                    || generator.growth <= BigNumber.Zero)
                    throw new ContentImportException(
                        $"generator '{generator.Id}': a cost block needs a currency, a positive baseCost, and a positive growth.");
                scope.generators.Add(generator);
            }

            foreach (var upgradeDto in dto.upgrades)
            {
                var upgrade = (UpgradeDefinition)build.Built[upgradeDto];
                upgrade.gate = BuildCondition(build, scope, upgradeDto.gate);
                upgrade.ownedWhen = BuildCondition(build, scope, upgradeDto.ownedWhen);
                upgrade.costCurrency = Resolve<CurrencyDefinition>(build, scope, upgradeDto.costCurrency, "costCurrency");
                upgrade.cost = upgradeDto.cost;
                // The currency is ALWAYS required - Purchasing dereferences it -
                // and only the amount may be zero, which is legal content.
                if (upgrade.costCurrency == null || upgrade.cost < BigNumber.Zero)
                    throw new ContentImportException(
                        $"upgrade '{upgrade.Id}': a cost block needs a currency and a nonnegative amount.");
                upgrade.effects = upgradeDto.effects.Select(e => BuildEffect(build, scope, e)).ToList();
                upgrade.actions = upgradeDto.actions.Select(a => BuildAction(build, scope, a)).ToList();
                upgrade.levels = upgradeDto.levels == null
                    ? new List<UpgradeLevel>()
                    : upgradeDto.levels.Select(l => Level(build, scope, upgrade, l)).ToList();
                // An asset cannot tell an empty list from an absent one, so an
                // authored empty `levels` is refused here rather than importing
                // as a one-purchase upgrade (12.12).
                if (upgradeDto.levels != null && upgradeDto.levels.Count == 0)
                    throw new ContentImportException(
                        $"upgrade '{upgrade.Id}': `levels` is authored empty - a levelled upgrade has at least one level, and an upgrade with none omits the key.");
                upgrade.icon = Icon(upgrade, upgradeDto.icon);
                scope.upgrades.Add(upgrade);
            }

            foreach (var modifierDto in dto.modifiers)
            {
                var modifier = (ModifierDefinition)build.Built[modifierDto];
                modifier.stacking = modifierDto.stacking;
                modifier.effects = modifierDto.effects.Select(e => BuildEffect(build, scope, e)).ToList();
                modifier.appliesWhen = BuildCondition(build, scope, modifierDto.appliesWhen);
                modifier.timer = modifierDto.timer;
                modifier.activeAfterSeconds = modifierDto.activeAfterSeconds;
                scope.modifiers.Add(modifier);
            }

            // Usage, not declaration: an entry resolves like any other reference,
            // outward from the scope that uses it.
            foreach (var id in dto.permanentModifiers)
                scope.permanentModifiers.Add(Resolve<ModifierDefinition>(build, scope, id, "permanentModifiers"));

            foreach (var barDto in dto.bars)
            {
                var bar = (BarDefinition)build.Built[barDto];
                // Each consumed currency resolves outward from the bar's scope,
                // like every other currency operand (12.7).
                bar.consumes = barDto.consumes
                    .Select(c => new ConsumesEntry
                    {
                        currency = Resolve<CurrencyDefinition>(build, scope, c.currency, "consumes"),
                        amount = c.amount,
                    })
                    .ToList();
                bar.fillAmount = barDto.fillAmount;
                bar.fillRate = barDto.fillRate;
                bar.repeatWhen = BuildCondition(build, scope, barDto.repeatWhen);
                bar.tap = string.IsNullOrEmpty(barDto.tap)
                    ? null
                    : Resolve<ProducerDefinition>(build, scope, barDto.tap, "tap");
                bar.level = string.IsNullOrEmpty(barDto.level)
                    ? null
                    : Resolve<GeneratorDefinition>(build, scope, barDto.level, "level");
                bar.automation = string.IsNullOrEmpty(barDto.automation)
                    ? null
                    : Resolve<UpgradeDefinition>(build, scope, barDto.automation, "automation");
                bar.availableWhen = BuildCondition(build, scope, barDto.availableWhen);
                bar.onComplete = barDto.onComplete.Select(a => BuildAction(build, scope, a)).ToList();
                bar.perFill = barDto.perFill
                    .Select(p => new PerFillEntry { effect = BuildEffect(build, scope, p.effect), growth = p.growth })
                    .ToList();
                scope.bars.Add(bar);
            }

            foreach (var groupDto in dto.groups)
            {
                var group = (GroupDefinition)build.Built[groupDto];
                group.maxActive = groupDto.maxActive;
                group.members = new List<Definition>();
                foreach (var memberId in groupDto.members)
                {
                    // This scope's OWN declarations and no walk: a group lists
                    // what its own scope declares, so a member found further out
                    // would put the active set and the member in two homes
                    // (12.7).
                    if (!build.Declared[scope].TryGetValue(memberId, out var member))
                        throw new ContentImportException(
                            $"group '{group.Id}' lists '{memberId}', which scope '{scope.Id}' does not declare - a group lists what its own scope declares (12.7).");
                    group.members.Add(member);
                }
                scope.groups.Add(group);
            }

            foreach (var triggerDto in dto.triggers)
            {
                var trigger = (TriggerDefinition)build.Built[triggerDto];
                trigger.condition = BuildCondition(build, scope, triggerDto.condition);
                trigger.actions = triggerDto.actions.Select(a => BuildAction(build, scope, a)).ToList();
                scope.triggers.Add(trigger);
            }

            if (scope is InteriorDefinition interior)
            {
                interior.events.Clear();
                foreach (var eventDto in dto.events)
                {
                    var evt = (EventDefinition)build.Built[eventDto];
                    evt.availableWhen = BuildCondition(build, scope, eventDto.availableWhen);
                    evt.goal = BuildCondition(build, scope, eventDto.goal);
                    evt.completedWhen = BuildCondition(build, scope, eventDto.completedWhen);
                    evt.timeLimitSeconds = eventDto.timeLimitSeconds;
                    evt.handicaps = eventDto.handicaps.Select(e => BuildEffect(build, scope, e)).ToList();
                    evt.onEntry = eventDto.onEntry.Select(a => BuildAction(build, scope, a)).ToList();
                    evt.rewards = eventDto.rewards.Select(a => BuildAction(build, scope, a)).ToList();
                    evt.onEnd = eventDto.onEnd.Select(a => BuildAction(build, scope, a)).ToList();
                    interior.events.Add(evt);
                }
                interior.rung = dto.rung == null
                    ? null
                    : new Rung
                    {
                        label = dto.rung.label,
                        info = dto.rung.info,
                        confirmText = dto.rung.confirmText,
                        offerCondition = BuildCondition(build, scope, dto.rung.offerCondition),
                        actions = dto.rung.actions.Select(a => BuildAction(build, scope, a)).ToList(),
                    };
            }

            // The blocks only a chapter carries: its unlock gate, boundary
            // cards, and the screen that binds them.
            if (scope is ChapterDefinition chapter)
            {
                // An omitted unlock keeps the backward-compatible open gate.
                // Authored conditions resolve from the chapter, whose outward
                // chain continues through the composed root.
                chapter.unlock = dto.unlock == null
                    ? new Always()
                    : BuildCondition(build, scope, dto.unlock);

                // A beat's gate and its latch resolve outward from the CHAPTER,
                // which declares the beat and is where the row rebases to judge
                // it (section 10, 12.11).
                chapter.storyBeats.Clear();
                foreach (var beatDto in dto.storyBeats)
                {
                    var beat = (StoryBeatDefinition)build.Built[beatDto];
                    beat.text = beatDto.text;
                    beat.availableWhen = BuildCondition(build, scope, beatDto.availableWhen);
                    beat.seenFlag = beatDto.seenFlag;
                    beat.opensWhenAvailable = beatDto.opensWhenAvailable;
                    chapter.storyBeats.Add(beat);
                }

                // The screen, rebuilt wholesale like every other nested authored
                // object: nothing outside references a section, so there is no
                // identity to preserve across an import.
                chapter.sections.Clear();
                foreach (var sectionDto in dto.sections)
                {
                    // Tree-wide like ResetScope's: the runtime reads it downward
                    // from the chapter node it already holds, and whether the
                    // scope is legal from here is the pass's reach check (12.12).
                    var sectionScope = ResolveScope(build, sectionDto.scopeId, "section scope");
                    var section = new UI.SectionDefinition
                    {
                        title = sectionDto.title,
                        description = sectionDto.description,
                        // The gate's references resolve outward from the
                        // section's own evaluation scope, which is what lets a
                        // chapter's section read a tier-declared flag (12.11).
                        visibleWhen = BuildCondition(build, sectionScope, sectionDto.visibleWhen),
                        scope = sectionScope,
                        layout = sectionDto.layout,
                    };
                    foreach (var moduleDto in sectionDto.modules)
                        section.modules.Add(BuildModule(build, chapter, sectionScope, moduleDto));
                    chapter.sections.Add(section);
                }
            }

            foreach (var child in dto.children)
            {
                scope.children.Add(build.ScopesById[child.id]);
                WireScope(build, child);
            }
        }

        // One module, in the order that breaks the default's circularity: the
        // content id wants a scope to resolve from, and the default scope comes
        // from the content's own home (12.11). An authored scope wins; with
        // none, the content resolves from the SECTION's scope and its home
        // supplies the default; with neither, the section's scope stands. The
        // result is NORMALIZED - every written module carries a concrete scope,
        // so the runtime computes no default.
        private static UI.ModuleDefinition BuildModule(Build build, ChapterDefinition chapter,
                                                       ScopeDefinition sectionScope, ModuleDto dto)
        {
            ScopeDefinition moduleScope;
            Definition content = null;
            if (!string.IsNullOrEmpty(dto.scopeId))
            {
                moduleScope = ResolveScope(build, dto.scopeId, "module scope");
                if (!string.IsNullOrEmpty(dto.contentId))
                    content = Resolve<Definition>(build, moduleScope, dto.contentId, "module content");
            }
            else if (!string.IsNullOrEmpty(dto.contentId))
            {
                content = ResolveWithHome(build, sectionScope, dto.contentId, "module content", out var home);
                // Root-owned content (Roadies) is readable from every chain, so
                // a home outside this chapter's subtree lands the module on the
                // chapter rather than off its own screen (12.11).
                moduleScope = InSubtreeOf(build, chapter, home) ? home : chapter;
            }
            else
            {
                moduleScope = sectionScope;
            }

            return new UI.ModuleDefinition
            {
                prefabId = dto.prefabId,
                content = content,
                // Built once the scope is known: the gate reads outward from the
                // module's own evaluation scope, not the section's.
                visibleWhen = BuildCondition(build, moduleScope, dto.visibleWhen),
                scope = moduleScope,
                buyControl = dto.buyControl,
            };
        }

        // Each authored name resolves like any other reference, outward from the
        // scope the entry sits on. Naming more than one target is the validation
        // pass's finding (12.2); naming NONE has no field to write at all, so it
        // is refused here.
        private static ProducesEntry Entry(Build build, ScopeDefinition scope, ProducesDto dto)
        {
            var entry = new ProducesEntry
            {
                currency = Resolve<CurrencyDefinition>(build, scope, dto.currency, "produces entry"),
                generator = Resolve<GeneratorDefinition>(build, scope, dto.generator, "produces entry"),
                bar = Resolve<BarDefinition>(build, scope, dto.bar, "produces entry"),
                stat = dto.stat,
                value = dto.value,
                condition = BuildCondition(build, scope, dto.condition),
            };
            if (entry.Target == null)
                throw new ContentImportException(
                    $"a produces entry at '{scope.Id}' names no target (currency, generator or bar).");
            return entry;
        }

        // One count threshold (12.7). Its effects take the Effect JSON keys, but
        // the owner is a REFERENCE, not a selector: a threshold names one row,
        // resolved outward from the generator's scope like every other
        // reference, or the generator itself when it names none. The factor is
        // a constant, since the toast prints it as the gather multiplies it.
        private static CountThreshold Threshold(Build build, ScopeDefinition scope, GeneratorDefinition generator,
                                                ThresholdDto dto)
        {
            if (dto == null)
                throw new ContentImportException($"generator '{generator.Id}': a null threshold.");
            var threshold = new CountThreshold { count = dto.count };
            foreach (var effect in dto.effects)
            {
                if (effect == null)
                    throw new ContentImportException(
                        $"generator '{generator.Id}': a null effect on the threshold at {dto.count}.");
                if (effect.formula != null)
                    throw new ContentImportException(
                        $"generator '{generator.Id}': the threshold at {dto.count} authors a formula - a threshold's factor is a constant multiplier (12.7).");
                threshold.effects.Add(new ThresholdEffect
                {
                    target = string.IsNullOrEmpty(effect.target)
                        ? generator
                        : Resolve<Definition>(build, scope, effect.target, "threshold target"),
                    currencyId = effect.currencyId,
                    stat = effect.stat,
                    multiplier = effect.multiplier,
                });
            }
            return threshold;
        }

        // An upgrade's tile glyph (12.11): the PNG its authored stem names under
        // IconPath, or null when none is authored. A stem naming no such file
        // aborts, since the tile would otherwise fall back to the shared pick
        // without anyone having asked for it.
        private static Texture2D Icon(UpgradeDefinition upgrade, string stem)
        {
            if (stem == null)
                return null;
            var path = IconPath + "/" + stem + ".png";
            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (texture == null)
                throw new ContentImportException(
                    $"upgrade '{upgrade.Id}': `icon` names '{path}', and no texture is there.");
            return texture;
        }

        // One level of a levelled upgrade (design doc 4), built from the
        // upgrade's own scope like the upgrade's own effects and actions. The
        // price's sign and the level's content are the validation pass's.
        private static UpgradeLevel Level(Build build, ScopeDefinition scope, UpgradeDefinition upgrade,
                                          UpgradeLevelDto dto)
        {
            if (dto == null)
                throw new ContentImportException($"upgrade '{upgrade.Id}': a null level.");
            return new UpgradeLevel
            {
                cost = dto.cost,
                effects = dto.effects.Select(e => BuildEffect(build, scope, e)).ToList(),
                description = dto.description,
                actions = dto.actions.Select(a => BuildAction(build, scope, a)).ToList(),
            };
        }

        private static Effect BuildEffect(Build build, ScopeDefinition scope, EffectDto dto)
        {
            if (dto == null)
                throw new ContentImportException($"a null effect at '{scope.Id}'.");
            return new Effect
            {
                // Selectors stay strings: target and currencyId are id-or-tag
                // MATCH strings the gather evaluates, never references (12.2).
                target = dto.target,
                currencyId = dto.currencyId,
                stat = dto.stat,
                multiplier = dto.multiplier,
                formula = BuildMultiplierFormula(build, scope, dto.formula),
            };
        }

        // ---- the polymorphic kinds ----

        private static Condition BuildCondition(Build build, ScopeDefinition scope, ConditionDto dto)
        {
            if (dto == null)
                return null;
            Condition condition = dto switch
            {
                CurrencyAtLeastDto d => new CurrencyAtLeast
                    { currency = Resolve<CurrencyDefinition>(build, scope, d.currency, "CurrencyAtLeast"), threshold = d.threshold },
                EarnedTotalAtLeastDto d => new EarnedTotalAtLeast
                    { currency = Resolve<CurrencyDefinition>(build, scope, d.currency, "EarnedTotalAtLeast"), threshold = d.threshold },
                CurrencyExceedsDto d => new CurrencyExceeds
                {
                    currency = Resolve<CurrencyDefinition>(build, scope, d.currency, "CurrencyExceeds"),
                    other = Resolve<CurrencyDefinition>(build, scope, d.other, "CurrencyExceeds"),
                },
                OwnedCountAtLeastDto d => new OwnedCountAtLeast
                    { generator = Resolve<GeneratorDefinition>(build, scope, d.generator, "OwnedCountAtLeast"), count = d.count },
                FlagSetDto d => new FlagSet { flagId = d.flagId },
                UpgradePurchasedDto d => new UpgradePurchased
                    { upgrade = Resolve<UpgradeDefinition>(build, scope, d.upgrade, "UpgradePurchased") },
                BuffActiveDto d => new BuffActive
                    { modifier = Resolve<ModifierDefinition>(build, scope, d.modifier, "BuffActive") },
                HasEntitlementDto d => new HasEntitlement { entitlementId = d.entitlementId },
                BarsCompletedDto d => new BarsCompleted
                    { group = Resolve<GroupDefinition>(build, scope, d.group, "BarsCompleted"), count = d.count },
                EventRecordExistsDto => new EventRecordExists(),
                EventRewardPendingDto => new EventRewardPending(),
                AlwaysDto => new Always(),
                IdleAccumulationDto => new IdleAccumulation(),
                AllDto d => new All { conditions = d.conditions.Select(c => BuildCondition(build, scope, c)).ToList() },
                AnyDto d => new Any { conditions = d.conditions.Select(c => BuildCondition(build, scope, c)).ToList() },
                NotDto d => new Not { condition = BuildCondition(build, scope, d.condition) },
                _ => throw new ContentImportException($"condition kind '{dto.type}' has no builder."),
            };
            condition.uiText = dto.uiText;
            return condition;
        }

        private static GameAction BuildAction(Build build, ScopeDefinition scope, ActionDto dto) => dto switch
        {
            null => throw new ContentImportException($"a null action at '{scope.Id}'."),
            AddCurrencyDto d => new AddCurrency
            {
                currencies = d.currencies.Select(id => Resolve<CurrencyDefinition>(build, scope, id, "AddCurrency")).ToList(),
                amount = d.amount,
                formula = BuildPayoutFormula(build, scope, d.formula),
            },
            SetCurrencyDto d => new SetCurrency
            {
                currency = Resolve<CurrencyDefinition>(build, scope, d.currency, "SetCurrency"),
                amount = d.amount,
                formula = BuildPayoutFormula(build, scope, d.formula),
            },
            AddSongDto d => new AddSong { title = d.title },
            FireGeneratorYieldDto d => new FireGeneratorYield
                { generator = Resolve<GeneratorDefinition>(build, scope, d.generator, "FireGeneratorYield") },
            SetFlagDto d => new SetFlag { flagId = d.flagId },
            ExtendTimerDto d => new ExtendTimer { timer = d.timer, seconds = d.seconds, capSeconds = d.capSeconds },
            AddModifierDto d => new AddModifier
            {
                scope = ResolveScope(build, d.scope, "AddModifier"),
                modifier = Resolve<ModifierDefinition>(build, scope, d.modifier, "AddModifier"),
            },
            RemoveModifierDto d => new RemoveModifier
            {
                scope = ResolveScope(build, d.scope, "RemoveModifier"),
                modifier = Resolve<ModifierDefinition>(build, scope, d.modifier, "RemoveModifier"),
            },
            ResetScopeDto d => new ResetScope { scope = ResolveScope(build, d.scope, "ResetScope") },
            ExecuteRungDto d => new ExecuteRung { tier = ResolveScope(build, d.tier, "ExecuteRung") as InteriorDefinition
                ?? throw new ContentImportException($"ExecuteRung names '{d.tier}', which has no rung field - only an interior scope does (12.3).") },
            RestartScopeDto d => new RestartScope { scope = ResolveScope(build, d.scope, "RestartScope") },
            _ => throw new ContentImportException($"action kind '{dto.type}' has no builder."),
        };

        private static PayoutFormula BuildPayoutFormula(Build build, ScopeDefinition scope, PayoutFormulaDto dto) => dto switch
        {
            null => null,
            ConstantFormulaDto d => new ConstantFormula { value = d.value },
            RootCurveFormulaDto d => new RootCurveFormula
            {
                currency = Resolve<CurrencyDefinition>(build, scope, d.currency, "RootCurveFormula"),
                reads = d.reads,
                divisor = d.divisor,
                exponent = d.exponent,
            },
            _ => throw new ContentImportException($"payout formula kind '{dto.type}' has no builder."),
        };

        private static MultiplierFormula BuildMultiplierFormula(Build build, ScopeDefinition scope, MultiplierFormulaDto dto) => dto switch
        {
            null => null,
            LinearOnBalanceDto d => new LinearOnBalance
                { currency = Resolve<CurrencyDefinition>(build, scope, d.currency, "LinearOnBalance"), coefficient = d.coefficient },
            LinearOnOwnedCountDto d => new LinearOnOwnedCount
            {
                generator = Resolve<GeneratorDefinition>(build, scope, d.generator, "LinearOnOwnedCount"),
                coefficient = d.coefficient,
                purchasedOnly = d.purchasedOnly,
            },
            DebtFactorDto d => new DebtFactor
            {
                currencies = d.currencies.Select(id => Resolve<CurrencyDefinition>(build, scope, id, "DebtFactor")).ToList(),
                combine = d.combine,
                coefficient = d.coefficient,
                relief = string.IsNullOrEmpty(d.relief) ? null : Resolve<CurrencyDefinition>(build, scope, d.relief, "DebtFactor"),
            },
            LogOnBalanceDto d => new LogOnBalance
                { currency = Resolve<CurrencyDefinition>(build, scope, d.currency, "LogOnBalance"), coefficient = d.coefficient },
            InverseOfBalanceDto d => new InverseOfBalance
                { currency = Resolve<CurrencyDefinition>(build, scope, d.currency, "InverseOfBalance") },
            RoadieTotalBoostDto d => new RoadieTotalBoost { perRoadie = d.perRoadie },
            RoadieActiveBoostDto d => new RoadieActiveBoost { perRoadie = d.perRoadie },
            _ => throw new ContentImportException($"multiplier formula kind '{dto.type}' has no builder."),
        };

        // ---- reference resolution ----

        // An ordinary reference resolves by walking the authored tree OUTWARD
        // from the scope it sits on - the document's own chain, then the union's
        // candidate root chain. Import-time reach therefore equals runtime
        // reach, and sibling scopes reusing an id can never cross-wire.
        private static T Resolve<T>(Build build, ScopeDefinition from, string id, string use) where T : Definition
        {
            if (string.IsNullOrEmpty(id))
                return null;
            var found = ResolveWithHome(build, from, id, use, out _);
            return found as T
                   ?? throw new ContentImportException(
                       $"{use} at '{from.Id}' names '{id}', which is a {found.GetType().Name} and not a {typeof(T).Name}.");
        }

        // The one outward walk, reporting the scope that declared the hit. A
        // module's default evaluation scope is its content's HOME, and the
        // definition alone cannot say where that is (12.11).
        private static Definition ResolveWithHome(Build build, ScopeDefinition from, string id, string use,
                                                  out ScopeDefinition home)
        {
            for (var scope = from; scope != null; scope = Parent(build, scope))
            {
                if (!build.Declared[scope].TryGetValue(id, out var found))
                    continue;
                home = scope;
                return found;
            }
            throw new ContentImportException(
                $"{use} at '{from.Id}' names '{id}', which nothing on its chain declares (12.14.5).");
        }

        // The composed tree the pass walks does not exist during the build, so
        // subtree membership is answered off the parent map the resolver uses.
        private static bool InSubtreeOf(Build build, ScopeDefinition top, ScopeDefinition node)
        {
            for (var scope = node; scope != null; scope = Parent(build, scope))
                if (scope == top)
                    return true;
            return false;
        }

        // SCOPE references resolve tree-wide: scope ids are tree-wide unique, so
        // the capstone's ExecuteRung(tier1) names a child from the union.
        // Whether the named scope is legal from that site is each class's own
        // 12.12 reach check, not this.
        private static ScopeDefinition ResolveScope(Build build, string id, string use)
        {
            if (string.IsNullOrEmpty(id))
                throw new ContentImportException($"{use} names no scope.");
            if (build.ScopesById.TryGetValue(id, out var scope))
                return scope;
            throw new ContentImportException($"{use} names scope '{id}', which no document declares.");
        }

        private static ScopeDefinition Parent(Build build, ScopeDefinition scope)
        {
            if (build.Parents.TryGetValue(scope, out var parent))
                return parent;
            // A chapter's parent is the candidate root: the union is composed,
            // so the chain out of a document continues into root.json.
            return scope is ChapterDefinition ? build.Root : null;
        }

        // ---- lints over the assembled union ----

        // The refusal is per CHAIN, exactly the uniqueness the runtime owns
        // (12.12) - sibling scopes reusing an id is legal authoring.
        private static void LintChainIds(Build build)
        {
            void Walk(ScopeDefinition scope, Dictionary<string, string> visible)
            {
                var here = new Dictionary<string, string>(visible);
                foreach (var pair in build.Declared[scope])
                {
                    if (here.TryGetValue(pair.Key, out var existing))
                        throw new ContentImportException(
                            $"'{pair.Key}' is declared twice on the chain at '{scope.Id}': {existing} and '{scope.Id}'.");
                    here[pair.Key] = $"'{scope.Id}'";
                }
                foreach (var child in ChildrenOf(build, scope))
                    Walk(child, here);
            }
            Walk(build.Root, new Dictionary<string, string>());
        }

        private static IEnumerable<ScopeDefinition> ChildrenOf(Build build, ScopeDefinition scope) =>
            scope == build.Root ? build.Content.Chapters : (IEnumerable<ScopeDefinition>)scope.children;

        // Every target path lands inside the managed directory, and no two
        // collide - `cash` and `Cash` on two chains are legal identity but one
        // file on Windows.
        private static void LintPaths(Build build, Options options)
        {
            var byLoweredPath = new Dictionary<string, Definition>();
            var managed = options.AssetRoot.TrimEnd('/') + "/";
            foreach (var pair in build.Paths)
            {
                if (!pair.Value.StartsWith(managed, StringComparison.Ordinal))
                    throw new ContentImportException($"'{pair.Key.Id}' would be written to '{pair.Value}', outside '{managed}'.");
                var key = pair.Value.ToLowerInvariant();
                if (byLoweredPath.TryGetValue(key, out var existing))
                    throw new ContentImportException(
                        $"'{existing.Id}' and '{pair.Key.Id}' both map to '{pair.Value}' - one file cannot hold two definitions.");
                byLoweredPath[key] = pair.Key;

                // What is ALREADY at the path is the writer's business too. This
                // importer will not delete an orphan, and CreateAsset replaces
                // whatever sits at its target - the same act with less warning.
                //
                // The question is FILESYSTEM occupancy, not what the
                // AssetDatabase can load: a stray file, a malformed asset, or one
                // whose script no longer binds is invisible to a load and still
                // very much there. So a load only decides the MESSAGE, and only
                // an asset of the kind we are about to write is ours to update
                // in place.
                // Ownership is the MAIN asset's type. A typed load returns the
                // first object of that type in the file, and one file can hold
                // several - so a foreign container with a matching SUBASSET
                // would read as ours, and the write pass would rewire and save
                // somebody else's file. Everything this importer writes is a
                // main asset, by CreateAsset, so nothing legitimate is lost.
                var occupant = AssetDatabase.LoadMainAssetAtPath(pair.Value);
                var mine = occupant != null && occupant.GetType() == pair.Key.GetType();
                if (!mine && (File.Exists(pair.Value) || Directory.Exists(pair.Value)))
                    throw new ContentImportException(occupant != null
                        ? $"'{pair.Value}' already holds a {occupant.GetType().Name} and '{pair.Key.Id}' is a {pair.Key.GetType().Name} - move or delete it by hand."
                        : $"'{pair.Value}' is occupied by something the AssetDatabase cannot load, and '{pair.Key.Id}' would overwrite it - move or delete it by hand.");
            }
        }

        // ---- asset paths and writing ----

        private static string FamilyOf(Type type)
        {
            if (type == typeof(CurrencyDefinition)) return "Currencies";
            if (type == typeof(ProducerDefinition)) return "Producers";
            if (type == typeof(GeneratorDefinition)) return "Generators";
            if (type == typeof(UpgradeDefinition)) return "Upgrades";
            if (type == typeof(ModifierDefinition)) return "Modifiers";
            if (type == typeof(GroupDefinition)) return "Groups";
            if (type == typeof(BarDefinition)) return "Bars";
            if (type == typeof(EventDefinition)) return "Events";
            if (type == typeof(StoryBeatDefinition)) return "StoryBeats";
            if (type == typeof(TriggerDefinition)) return "Triggers";
            throw new ContentImportException($"{type.Name} has no asset family.");
        }

        // Grouped DOCUMENT then FAMILY, so a chapter's assets sit together and
        // each family folder is a per-chapter list rather than a game-wide one.
        // A scope asset sits at its document root.
        private static string AssetPath(Options options, string documentId, string family, string id) =>
            $"{options.AssetRoot}/{documentId}/{family}/{id}.asset";

        private static string ScopeAssetPath(Options options, string documentId, string id) =>
            $"{options.AssetRoot}/{documentId}/{id}.asset";

        // Update-in-place: the existing asset is loaded and overwritten, so
        // GUIDs survive and every direct reference stays intact.
        private static Definition LoadOrCreate(Type type, string path)
        {
            // The MAIN asset's type, for the reason LintPaths gives: a typed
            // load can hand back a subasset of a file that is not ours.
            var existing = AssetDatabase.LoadMainAssetAtPath(path);
            if (existing != null && existing.GetType() == type)
            {
                // Reset to a blank instance's state before the build fills it:
                // the JSON is the whole of the asset, and the previous import's
                // [SerializeReference] objects go with their managed reference
                // ids, which AssignStableReferenceIds hands to this import's.
                var name = existing.name;
                var blank = ScriptableObject.CreateInstance(type);
                EditorUtility.CopySerialized(blank, existing);
                UnityEngine.Object.DestroyImmediate(blank);
                existing.name = name;
                // The copy replaces the data, not the host's id registry; one
                // serialization of the blank state is what releases the ids.
                using (new SerializedObject(existing)) { }
                return (Definition)existing;
            }
            // Preflight refuses an occupied path, so arriving here with one
            // occupied means the two passes disagree - never a licence to
            // overwrite, which is what CreateAsset would do next.
            if (File.Exists(path) || Directory.Exists(path))
                throw new ContentImportException(
                    $"'{path}' is occupied by something the preflight did not see.", true);
            EnsureFolder(Path.GetDirectoryName(path).Replace('\\', '/'));
            var created = (Definition)ScriptableObject.CreateInstance(type);
            AssetDatabase.CreateAsset(created, path);
            return created;
        }

        // Every [SerializeReference] object on a written asset takes as its id
        // a hash of its field path on that asset ("rung.actions[2]",
        // "effects[0].formula"), so the same content serializes to the same
        // bytes on every import and a reimport's diff shows only real changes.
        // The build makes each of these objects fresh, and an object the
        // serializer ids itself gets a random id, so left alone every asset
        // holding one would be rewritten with nothing but its rid lines
        // changed. An edit moves only the ids of references whose position
        // moved.
        //
        // The walk reads the host's LIVE object graph by reflection, picking
        // fields the way Unity's serializer does, and never serializes the
        // host: Unity gives an object its id the first time the host
        // serializes with it, and SetManagedReferenceIdForObject refuses to
        // change an id once given. Serializing afterwards is the audit - an
        // id on the host that is neither null nor one assigned here is a
        // reference the walk missed, and that fails the import rather than
        // writing a random id.
        private static void AssignStableReferenceIds(Definition host, string assetPath)
        {
            var found = new List<(string Path, object Value)>();
            var entered = new List<object>();
            Walk(host, host.GetType(), "");

            var claimed = new Dictionary<long, string>();
            foreach (var (path, value) in found)
            {
                var id = Fnv1a64(path) & long.MaxValue;
                if (claimed.TryGetValue(id, out var other))
                    throw new ContentImportException(
                        $"'{assetPath}': the managed references at '{other}' and '{path}' hash to the same id {id}.", true);
                claimed.Add(id, path);
                if (!UnityEngine.Serialization.ManagedReferenceUtility.SetManagedReferenceIdForObject(host, value, id))
                    throw new ContentImportException(
                        $"'{assetPath}': Unity refused managed reference id {id} for '{path}' - the object holds id " +
                        $"{UnityEngine.Serialization.ManagedReferenceUtility.GetManagedReferenceIdForObject(host, value)}, and id {id} is held by " +
                        $"{UnityEngine.Serialization.ManagedReferenceUtility.GetManagedReference(host, id)?.GetType().Name ?? "nothing"}.", true);
            }

            using (new SerializedObject(host)) { }
            foreach (var id in UnityEngine.Serialization.ManagedReferenceUtility.GetManagedReferenceIds(host))
                if (id != UnityEngine.Serialization.ManagedReferenceUtility.RefIdNull && !claimed.ContainsKey(id))
                    throw new ContentImportException(
                        $"'{assetPath}': managed reference id {id} is on the asset but the field walk never reached its object.", true);

            // A node's serialized fields. A plain field is walked as its
            // declared type, the way Unity stores it; a reference is walked as
            // the object's own type, which is what Unity records for it.
            void Walk(object node, Type type, string prefix)
            {
                if (!type.IsValueType)
                {
                    if (entered.Any(e => ReferenceEquals(e, node)))
                        return;
                    entered.Add(node);
                }
                foreach (var field in SerializedFields(type))
                {
                    var isReference = field.IsDefined(typeof(SerializeReference), false);
                    var isList = IsList(field.FieldType);
                    var declared = isList ? ElementType(field.FieldType) : field.FieldType;
                    if (!isReference && !IsComposite(declared))
                        continue;
                    var value = field.GetValue(node);
                    if (value == null)
                        continue;
                    var path = prefix + field.Name;
                    if (!isList)
                    {
                        Enter(value, declared, path, isReference);
                        continue;
                    }
                    var items = (System.Collections.IList)value;
                    for (var i = 0; i < items.Count; i++)
                        Enter(items[i], declared, $"{path}[{i}]", isReference);
                }
            }

            // Null stays RefIdNull. A reference reached twice keeps its first
            // path: one object, one id.
            void Enter(object value, Type declared, string path, bool isReference)
            {
                if (value == null)
                    return;
                if (!isReference)
                {
                    Walk(value, declared, path + ".");
                    return;
                }
                if (found.Any(f => ReferenceEquals(f.Value, value)))
                    return;
                found.Add((path, value));
                Walk(value, value.GetType(), path + ".");
            }

            // Unity's rule: instance fields, base class first, that are public
            // or [SerializeField] or [SerializeReference], and not readonly,
            // const, or [NonSerialized]. The engine's own base classes hold
            // nothing of the content's.
            static IEnumerable<System.Reflection.FieldInfo> SerializedFields(Type type)
            {
                var chain = new List<Type>();
                for (var t = type; t != null && t != typeof(object) && t != typeof(ScriptableObject)
                                   && t != typeof(UnityEngine.Object); t = t.BaseType)
                    chain.Add(t);
                chain.Reverse();
                const System.Reflection.BindingFlags Declared = System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.DeclaredOnly;
                foreach (var t in chain)
                foreach (var field in t.GetFields(Declared))
                {
                    if (field.IsInitOnly || field.IsLiteral || field.IsNotSerialized)
                        continue;
                    if (field.IsPublic || field.IsDefined(typeof(SerializeField), false)
                                       || field.IsDefined(typeof(SerializeReference), false))
                        yield return field;
                }
            }

            static bool IsList(Type type) =>
                type.IsArray || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>));

            static Type ElementType(Type list) =>
                list.IsArray ? list.GetElementType() : list.GetGenericArguments()[0];

            // A [Serializable] class or struct Unity stores inline. Another
            // asset is a UnityEngine.Object reference and is never entered.
            static bool IsComposite(Type type) =>
                !type.IsPrimitive && !type.IsEnum && type != typeof(string) && !IsList(type)
                && !typeof(UnityEngine.Object).IsAssignableFrom(type) && type.IsSerializable;

            static long Fnv1a64(string text)
            {
                unchecked
                {
                    var hash = 14695981039346656037UL;
                    foreach (var b in System.Text.Encoding.UTF8.GetBytes(text))
                    {
                        hash ^= b;
                        hash *= 1099511628211UL;
                    }
                    return (long)hash;
                }
            }
        }

        private static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder))
                return;
            var parent = Path.GetDirectoryName(folder).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
        }

        // ---- Addressables ----

        // Two kinds of entry and nothing else (12.14.5). Both live in ONE
        // PackTogether group: root-owned assets are implicit dependencies of the
        // root entry AND every chapter entry, and Addressables duplicates an
        // implicit dependency into every bundle referencing it - two `roadies`
        // instances at runtime would break the asset identity composition leans
        // on.
        private static void AssignAddressables(Build build, Options options)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
                throw new ContentImportException("no Addressables settings in this project.");
            var group = settings.FindGroup(options.GroupName) ?? settings.CreateGroup(
                options.GroupName, false, false, false, null,
                typeof(BundledAssetGroupSchema), typeof(ContentUpdateGroupSchema));
            // Not optional: without this schema the group builds no bundle at
            // all, and without PackTogether root's own assets duplicate into
            // every chapter's bundle - two `roadies` instances at runtime, and
            // the composition resolves by asset identity. A pre-existing group
            // missing it gets it, rather than the entries being registered under
            // a packing rule nobody set.
            var schema = group.GetSchema<BundledAssetGroupSchema>()
                         ?? group.AddSchema<BundledAssetGroupSchema>();
            schema.BundleMode = BundledAssetGroupSchema.BundlePackingMode.PackTogether;

            var rootEntry = settings.CreateOrMoveEntry(GuidOf(build.Paths[build.Root]), group);
            rootEntry.address = ContentDatabase.RootAddress;
            rootEntry.SetLabel(ContentDatabase.ChapterLabel, false, true);

            var authored = new HashSet<string>();
            foreach (var chapter in build.Content.Chapters)
            {
                var guid = GuidOf(build.Paths[chapter]);
                authored.Add(guid);
                var entry = settings.CreateOrMoveEntry(guid, group);
                entry.address = chapter.Id;
                entry.SetLabel(ContentDatabase.ChapterLabel, true, true);
            }

            // An orphaned chapter root loses the label - off the runtime roster,
            // still on disk. Deleting content is a human's call.
            foreach (var entry in group.entries.ToList())
            {
                if (entry.guid == rootEntry.guid || authored.Contains(entry.guid))
                    continue;
                // A renamed root leaves its old asset holding the FIXED address,
                // and an address is a primary key: two entries answering to
                // 'root' means boot loads whichever the catalogue reached first.
                // The entry goes; the asset stays, like every other orphan.
                if (entry.address == ContentDatabase.RootAddress)
                {
                    Debug.LogWarning($"Content import: '{AssetDatabase.GUIDToAssetPath(entry.guid)}' still claimed the '{ContentDatabase.RootAddress}' address - entry removed, asset left on disk.");
                    settings.RemoveAssetEntry(entry.guid, true);
                    continue;
                }
                if (!entry.labels.Contains(ContentDatabase.ChapterLabel))
                    continue;
                entry.SetLabel(ContentDatabase.ChapterLabel, false, true);
                Debug.LogWarning($"Content import: '{entry.address}' is no longer authored - de-labeled, not deleted.");
            }
            AssetDatabase.SaveAssets();
        }

        private static string GuidOf(string path)
        {
            var guid = AssetDatabase.AssetPathToGUID(path);
            if (string.IsNullOrEmpty(guid))
                throw new ContentImportException($"no asset was written at '{path}'.");
            return guid;
        }

        // What boot will load: the root at its address, the chapters off the
        // label. Validating the bare root asset would inspect nothing, since its
        // serialized child list is empty by contract.
        private static ComposedContent LoadPersisted(Options options)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var group = settings.FindGroup(options.GroupName);
            RootDefinition root = null;
            var chapters = new List<ChapterDefinition>();
            foreach (var entry in group.entries)
            {
                var path = AssetDatabase.GUIDToAssetPath(entry.guid);
                if (entry.address == ContentDatabase.RootAddress)
                    root = AssetDatabase.LoadAssetAtPath<RootDefinition>(path);
                else if (entry.labels.Contains(ContentDatabase.ChapterLabel))
                    chapters.Add(AssetDatabase.LoadAssetAtPath<ChapterDefinition>(path));
            }
            if (root == null)
                throw new ContentImportException($"no asset carries the '{ContentDatabase.RootAddress}' address after the write.");
            return ComposedContent.Compose(root, chapters);
        }

        // An asset in the managed folders that the documents no longer author is
        // reported, never deleted.
        private static void ReportOrphans(Build build, Options options)
        {
            var written = new HashSet<string>(build.Paths.Values, StringComparer.OrdinalIgnoreCase);
            foreach (var guid in AssetDatabase.FindAssets("t:" + nameof(Definition), new[] { options.AssetRoot }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!written.Contains(path))
                    Debug.LogWarning($"Content import: '{path}' is no longer authored by any document - left on disk.");
            }
        }
    }
}
