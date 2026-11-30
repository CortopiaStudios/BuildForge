using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BuildForge.Editor.Configuration;
using UnityEditor;
using UnityEditor.Build.Profile;
using UnityEngine;

namespace BuildForge.Editor.Core
{
    /// <summary>
    /// A single project-wide variant selects its BUILD_VARIANT define and optional
    /// rules for development mode, aliases and product marking. Once a project has
    /// variants every build names one of them; without variants none does. Builds resolve
    /// these before plugin hooks and restore temporary settings in finally.
    /// Editor Apply persists the selected variant's defines for iteration, never
    /// its development flags; the per-user ledger records only what it changed,
    /// so Revert, variant switches and builds undo that change and keep edits
    /// made to the profile since.
    /// </summary>
    internal static class BuildVariants
    {
        public const string Prefix = "BUILD_VARIANT_";

        /// <summary>
        /// The build window's variant selection after a (re)load. The window
        /// remembers the selection for the editor session only; in a fresh editor
        /// nothing is stored and the selection follows what is applied, so the
        /// window never shows a pending variant switch the user did not ask for.
        /// <paramref name="stored"/> is empty when nothing was remembered. Null when
        /// neither names a variant: nothing is picked, and Apply and the Build buttons
        /// wait for a pick, since once a project has variants every build names one.
        /// </summary>
        public static string RestoreSelection(string stored, string appliedVariant)
        {
            if (!string.IsNullOrEmpty(stored))
                return stored;
            return string.IsNullOrEmpty(appliedVariant) ? null : appliedVariant;
        }

        /// <summary>The value the window stores for a selection; the inverse of <see cref="RestoreSelection"/>.</summary>
        public static string StoreSelection(string variant)
            => variant ?? "";

        internal static BuildVariantRule RuleFor(string variant)
            => variant == null ? null : ForgeSettings.instance.VariantRules.FirstOrDefault(r => r != null &&
                string.Equals(r.Variant, variant, StringComparison.Ordinal));

        internal static bool ShouldMark(string variant)
        {
            var rule = RuleFor(variant);
            return rule?.MarkProductName switch
            {
                VariantOverride.Enabled => true,
                VariantOverride.Disabled => false,
                _ => ForgeSettings.instance.MarkVariantBuilds
            };
        }

        internal static string ConfigurationError(ForgeProfile profile = null)
            => ListWarning(Configured)
                ?? RulesError(ForgeSettings.instance.VariantRules, Configured)
                ?? (profile != null && profile.RestrictVariants
                    ? AllowedVariantsError(profile.AllowedVariants, Configured) : null);

        internal static string ProfileError(ForgeProfile profile, string variant)
        {
            var error = ConfigurationError(profile);
            if (error != null) return error;
            Resolve(variant, Configured, out error);
            if (error != null) return error;
            if (profile != null && !profile.SupportsVariant(variant))
                return $"Variant '{variant}' is not enabled for '{profile.DisplayName}'. " +
                    (string.IsNullOrWhiteSpace(profile.VariantRestrictionReason)
                        ? "Configure Allowed Variants in its Build Forge settings." : profile.VariantRestrictionReason);
            return profile?.BuildProfile != null
                ? VariantBuildSettings.ValidationError(profile.BuildProfile, RuleFor(variant)) : null;
        }

        // Validate all rules, not only the selected one: every rule owns its aliases
        // and can remove them while a different variant is being applied.
        internal static string RulesError(IReadOnlyList<BuildVariantRule> rules, IReadOnlyList<string> variants)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in rules ?? Array.Empty<BuildVariantRule>())
            {
                if (rule == null || string.IsNullOrWhiteSpace(rule.Variant))
                    return "A Variant Rule has an empty name. Choose a configured variant.";
                if (!(variants?.Contains(rule.Variant) ?? false))
                    return $"Variant Rule '{rule.Variant}' does not match a configured variant. Update the rule after renaming or removing a variant.";
                if (!names.Add(rule.Variant))
                    return $"Variant Rule '{rule.Variant}' is listed more than once. Keep one rule per variant.";
                if (!Enum.IsDefined(typeof(VariantOverride), rule.DevelopmentBuild)
                    || !Enum.IsDefined(typeof(VariantOverride), rule.MarkProductName)
                    || BuildConfigurationValues(rule.BuildConfiguration).Any(v => !Enum.IsDefined(v.GetType(), v)))
                    return $"Variant Rule '{rule.Variant}' contains an invalid override value.";
                var configuration = rule.BuildConfiguration;
                var developmentOptions = DevelopmentOptions(configuration)
                    .Where(o => o.value == VariantOverride.Enabled).Select(o => o.label).ToList();
                if (rule.DevelopmentBuild == VariantOverride.Disabled && developmentOptions.Count > 0)
                    return $"Variant Rule '{rule.Variant}' turns Development Build off but {string.Join(", ", developmentOptions)} on, " +
                           "which Unity uses only in development builds. Set Development Build to Enabled or Inherit, or turn the options off.";
                if (configuration.ScriptDebugging == VariantOverride.Disabled && configuration.WaitForManagedDebugger == VariantOverride.Enabled)
                    return $"Variant Rule '{rule.Variant}' turns Script Debugging off but Wait For Managed Debugger on, which needs Script Debugging.";
                var defines = new HashSet<string>(StringComparer.Ordinal);
                foreach (var define in rule.ScriptingDefines ?? new List<string>())
                {
                    if (string.IsNullOrEmpty(define) || define == "true" || define == "false"
                        || !Regex.IsMatch(define, @"\A[_\p{L}\p{Nl}][_\p{L}\p{Nl}\p{Nd}\p{Mn}\p{Mc}\p{Pc}]*\z"))
                        return $"Variant Rule '{rule.Variant}' has an invalid scripting define '{define}'. Enter one C# preprocessor identifier per element, without spaces or separators.";
                    if (IsVariantDefine(define) || define.StartsWith(BuildProfileDefines.Prefix, StringComparison.Ordinal))
                        return $"Variant Rule '{rule.Variant}' cannot own '{define}': BUILD_VARIANT_ and BUILD_PROFILE_ defines are generated by Build Forge.";
                    if (!defines.Add(define))
                        return $"Variant Rule '{rule.Variant}' lists scripting define '{define}' more than once.";
                }
                var unknown = UnknownVersionPlaceholder(rule.Version);
                if (unknown != null)
                    return $"Variant Rule '{rule.Variant}' has an unknown placeholder {unknown} in its Version. " +
                           "Use {Version}, {BuildNumber} or {Variant}.";
            }
            return null;
        }

        static IEnumerable<Enum> BuildConfigurationValues(VariantBuildConfiguration c) => new Enum[] {
            c.AutoconnectProfiler, c.DeepProfilingSupport, c.ScriptDebugging, c.WaitForManagedDebugger,
            c.CppCompilerConfiguration, c.Il2CppCodeGeneration, c.Il2CppStacktraceInformation,
            c.ManagedStrippingLevel, c.StripEngineCode, c.OptimizeMeshData, c.Compression, c.LinkTimeOptimization, c.DebugSymbols
        };

        static (string label, VariantOverride value)[] DevelopmentOptions(VariantBuildConfiguration c) => new[] {
            ("Autoconnect Profiler", c.AutoconnectProfiler), ("Deep Profiling Support", c.DeepProfilingSupport),
            ("Script Debugging", c.ScriptDebugging), ("Wait For Managed Debugger", c.WaitForManagedDebugger)
        };

        /// <summary>
        /// The rule's Build Configuration settings that builds of <paramref name="buildProfile"/>
        /// get, as "Label: Value" in the inspector's order: the ones not left to Inherit,
        /// without Build Profile settings the profile's platform doesn't have (Link Time
        /// Optimization and Debug Symbols outside Android). Empty without a rule.
        /// </summary>
        internal static List<string> DescribeBuildConfiguration(BuildVariantRule rule, BuildProfile buildProfile)
        {
            var shown = new List<string>();
            if (rule == null) return shown;
            var c = rule.BuildConfiguration;
            void Add(string label, Enum value, string profileField = null)
            {
                if (Convert.ToInt32(value) == 0 || (profileField != null && !VariantBuildSettings.HasSetting(buildProfile, profileField)))
                    return;
                var member = value.GetType().GetField(value.ToString());
                var name = member?.GetCustomAttributes(typeof(InspectorNameAttribute), false)
                    .OfType<InspectorNameAttribute>().FirstOrDefault()?.displayName ?? value.ToString();
                shown.Add($"{label}: {name}");
            }
            Add("Autoconnect Profiler", c.AutoconnectProfiler, "m_ConnectProfiler");
            Add("Deep Profiling Support", c.DeepProfilingSupport, "m_BuildWithDeepProfilingSupport");
            Add("Script Debugging", c.ScriptDebugging, "m_AllowDebugging");
            Add("Wait For Managed Debugger", c.WaitForManagedDebugger, "m_WaitForManagedDebugger");
            Add("C++ Compiler Configuration", c.CppCompilerConfiguration);
            Add("IL2CPP Code Generation", c.Il2CppCodeGeneration);
            Add("IL2CPP Stacktrace Information", c.Il2CppStacktraceInformation);
            Add("Managed Stripping Level", c.ManagedStrippingLevel);
            Add("Strip Engine Code", c.StripEngineCode);
            Add("Optimize Mesh Data", c.OptimizeMeshData);
            Add("Compression Method", c.Compression, "m_CompressionType");
            Add("Link Time Optimization", c.LinkTimeOptimization, "m_LinkTimeOptimization");
            Add("Debug Symbols", c.DebugSymbols, "m_DebugSymbolLevel");
            return shown;
        }

        static readonly string[] VersionPlaceholders = { "{Version}", "{BuildNumber}", "{Variant}" };

        /// <summary>The first placeholder in a Version template that Build Forge doesn't fill, or null.</summary>
        internal static string UnknownVersionPlaceholder(string template)
        {
            if (string.IsNullOrEmpty(template))
                return null;
            foreach (Match match in Regex.Matches(template, @"\{[^{}]*\}"))
                if (Array.IndexOf(VersionPlaceholders, match.Value) < 0)
                    return match.Value;
            return null;
        }

        /// <summary>
        /// The version a rule's Version template gives. Null, with <paramref name="error"/>
        /// set, when the template needs a build number the build doesn't have or
        /// gives an empty version.
        /// </summary>
        internal static string FormatVersion(string template, string version, string buildNumber, string variantName,
            out string error)
        {
            error = null;
            if (template.Contains("{BuildNumber}") && string.IsNullOrEmpty(buildNumber))
            {
                error = $"The Version '{template}' uses {{BuildNumber}}, but this build has no build number. " +
                        "Enable Build Number for the profile.";
                return null;
            }
            var formatted = template.Replace("{Version}", version ?? "")
                .Replace("{BuildNumber}", buildNumber ?? "")
                .Replace("{Variant}", variantName ?? "");
            if (string.IsNullOrWhiteSpace(formatted))
            {
                error = $"The Version '{template}' gives an empty version.";
                return null;
            }
            return formatted;
        }

        internal static string AllowedVariantsError(IReadOnlyList<string> allowed, IReadOnlyList<string> variants)
        {
            if ((allowed == null || allowed.Count == 0) && variants != null && variants.Count > 0)
                return "Restrict Variants is on, but Allowed Variants is empty, so the profile builds no variant. Allow at least one.";
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in allowed ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(name))
                    return "Allowed Variants contains an empty name. Remove it or enter a configured variant.";
                if (!(variants?.Contains(name) ?? false))
                    return $"Allowed Variants contains unknown variant '{name}'. Update the profile after renaming or removing a variant.";
                if (!names.Add(name))
                    return $"Allowed Variants lists '{name}' more than once.";
            }
            return null;
        }

        internal static string[] WithRuleDefines(IReadOnlyList<string> existing, string variant,
            IReadOnlyList<BuildVariantRule> rules)
        {
            var owned = new HashSet<string>((rules ?? Array.Empty<BuildVariantRule>())
                .Where(r => r != null).SelectMany(r => r.ScriptingDefines ?? new List<string>()));
            var filtered = (existing ?? Array.Empty<string>()).Where(d => !owned.Contains(d)).ToArray();
            var result = WithVariantDefine(filtered, variant, out _).ToList();
            var rule = variant == null ? null : rules?.FirstOrDefault(r => r != null && r.Variant == variant);
            if (rule?.ScriptingDefines != null)
                result.AddRange(rule.ScriptingDefines.Where(d => !string.IsNullOrWhiteSpace(d) && !result.Contains(d)));
            return result.ToArray();
        }

        /// <summary>
        /// The product name a build gets: "Game (Internal)" for a variant build
        /// when marking is on for it, so an internal build is recognizable on the
        /// device, in the window title and in the file name ({ProjectName} follows
        /// the product name). The variant you ship turns marking off in its rule.
        /// </summary>
        public static string MarkedProductName(string productName, string variant, bool markVariantBuilds)
        {
            if (!markVariantBuilds || string.IsNullOrEmpty(variant))
                return productName;
            return $"{productName} ({variant})";
        }

        /// <summary>The define a build with <paramref name="variant"/> carries, or null without a variant.</summary>
        public static string ExpectedDefine(string variant)
            => string.IsNullOrEmpty(variant) ? null : DefineFor(variant);

        /// <summary>The define for a variant name, sanitized like the profile define.</summary>
        public static string DefineFor(string variant) => BuildProfileDefines.MakeDefine(Prefix, variant);

        public static bool IsVariantDefine(string define)
            => define != null && define.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>
        /// The BUILD_VARIANT_ defines on a Unity Build Profile this machine has
        /// not applied. Apply writes one and every undo removes it, so on a
        /// profile that is not applied here one means the profile was saved while
        /// a variant was applied somewhere else: committed while applied, or saved
        /// by a build that did not finish. Empty when the profile is applied here.
        /// </summary>
        internal static string[] StrayDefines(IReadOnlyList<string> defines, bool appliedHere)
            => appliedHere
                ? Array.Empty<string>()
                : (defines ?? Array.Empty<string>()).Where(IsVariantDefine).ToArray();

        /// <summary>
        /// The defines without variant state this machine has no record of: every
        /// BUILD_VARIANT_ define and, when there was one, the aliases the variant
        /// rules own, which every build removes as well. A list without a variant
        /// define is the user's own and comes back unchanged.
        /// </summary>
        internal static string[] WithoutStrayVariantState(IReadOnlyList<string> defines, IReadOnlyList<BuildVariantRule> rules)
        {
            var list = defines ?? Array.Empty<string>();
            if (!list.Any(IsVariantDefine))
                return list.ToArray();
            var owned = new HashSet<string>((rules ?? Array.Empty<BuildVariantRule>())
                .Where(r => r != null).SelectMany(r => r.ScriptingDefines ?? new List<string>()));
            return list.Where(d => !IsVariantDefine(d) && !owned.Contains(d)).ToArray();
        }

        /// <summary>
        /// The warning for a Build Forge profile whose Unity Build Profile carries
        /// variant state this machine did not write, or null. Its defines compile
        /// into the editor here; builds recompute them. A Development Build flag
        /// that came with it (Apply wrote the rule's flags until it stopped, pre-1.0)
        /// would reach the builds of variants that leave it to the profile, so a flag
        /// the variant's rule sets is named too.
        /// </summary>
        internal static string StrayWarning(ForgeProfile profile, bool appliedHere)
        {
            var buildProfile = profile != null ? profile.BuildProfile : null;
            if (buildProfile == null) return null;
            var defines = buildProfile.scriptingDefines ?? Array.Empty<string>();
            var stray = StrayDefines(defines, appliedHere);
            if (stray.Length == 0) return null;

            var names = stray.Select(VariantNameFor).ToList();
            var rules = names.Where(n => n != null).Select(RuleFor).Where(r => r != null).ToList();
            var owned = new HashSet<string>(rules.SelectMany(r => r.ScriptingDefines ?? new List<string>()));
            var compiled = defines.Where(d => IsVariantDefine(d) || owned.Contains(d)).Distinct();
            var variants = string.Join(" and ", names.Select((n, i) =>
                n == null ? $"a variant that no longer exists ({stray[i]})" : $"variant '{n}'"));
            var text = $"Unity Build Profile '{buildProfile.name}' carries {string.Join(", ", stray)}, but no variant is applied to it " +
                       $"on this machine: it was saved while {variants} was applied, most likely on another machine and committed. " +
                       $"Its defines {string.Join(", ", compiled)} compile into the editor here; builds recompute them.";
            var inheriting = Configured.Where(v => (RuleFor(v)?.DevelopmentBuild ?? VariantOverride.Inherit) == VariantOverride.Inherit).ToList();
            if (inheriting.Count > 0
                && rules.Any(r => r.DevelopmentBuild != VariantOverride.Inherit) && VariantBuildSettings.IsDevelopment(buildProfile))
                text += " Development Build is on and the variant's rule sets it: unless that is the profile's own setting, builds of " +
                        string.Join(", ", inheriting.Select(v => $"'{v}'")) + " are development builds.";
            return text + " Revert to Baseline where it was applied and commit the Build Profile, or restore it from version control; " +
                   "Activate removes the defines here.";
        }

        /// <summary>The configured variant a define belongs to, or null.</summary>
        static string VariantNameFor(string define)
            => Configured.FirstOrDefault(v => DefineFor(v) == define);

        /// <summary>
        /// The variant a build uses: the exact configured name. Once a project has
        /// variants every build names one, and without variants none does; anything
        /// else sets <paramref name="error"/>. Never a silent pick.
        /// </summary>
        public static string Resolve(string name, IReadOnlyList<string> variants, out string error)
        {
            error = ListWarning(variants);
            if (error != null) return null;
            var hasVariants = variants != null && variants.Count > 0;
            if (string.IsNullOrWhiteSpace(name))
            {
                if (hasVariants)
                    error = $"No build variant given. This project has build variants, so every build names one ({Defined(variants)}).";
                return null;
            }
            if (!hasVariants)
            {
                error = $"Unknown build variant '{name.Trim()}': this project has no build variants " +
                        "(Project Settings > Build Forge > Build Variants).";
                return null;
            }
            var match = variants.FirstOrDefault(v => v == name.Trim());
            if (match != null)
                return match;
            error = $"Unknown build variant '{name.Trim()}' ({Defined(variants)}; Project Settings > Build Forge > Build Variants).";
            return null;
        }

        static string Defined(IReadOnlyList<string> variants)
            => "defined variants: " + string.Join(", ", variants.Select(v => $"'{v}'"));

        // A variant name is a folder in output paths ({Variant}) and an argument on the
        // command line: letters in any alphabet (with their combining marks), digits,
        // spaces, '-' and '_' only.
        static readonly Regex NotInVariantName = new Regex(@"[^\p{L}\p{M}\p{Nd} _-]");

        // The device names Windows reserves for files and folders, in any casing.
        static readonly HashSet<string> WindowsDeviceNames = new HashSet<string>(
            new[] { "CON", "PRN", "AUX", "NUL" }.Concat(Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })),
            StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Problems in the variant list: empty names, characters other than letters,
        /// digits, spaces, '-' and '_', a name that doesn't start with a letter or digit
        /// or that Windows reserves, duplicates, and two names that sanitize to the
        /// same define. Null when the list is fine.
        /// </summary>
        public static string ListWarning(IReadOnlyList<string> variants)
        {
            if (variants == null || variants.Count == 0)
                return null;
            if (variants.Any(string.IsNullOrWhiteSpace))
                return "A variant has an empty name.";
            var padded = variants.FirstOrDefault(v => v != v.Trim());
            if (padded != null)
                return $"Variant '{padded}' has leading or trailing whitespace. Remove the whitespace from its name.";
            foreach (var name in variants)
            {
                var invalid = NotInVariantName.Match(name);
                if (invalid.Success)
                    return $"Variant '{name}' contains '{invalid.Value}'. Use letters, digits, spaces, '-' and '_' only: " +
                           "a variant name is a folder in the output path and an argument on the command line.";
                if (!char.IsLetterOrDigit(name[0]))
                    return $"Variant '{name}' must start with a letter or digit.";
                if (WindowsDeviceNames.Contains(name))
                    return $"Variant '{name}' is a device name Windows reserves, so no folder may have it. Pick another name.";
            }
            var duplicate = variants.GroupBy(v => v).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
                return $"Variant '{duplicate.Key}' is listed more than once.";
            var collision = variants.GroupBy(DefineFor).FirstOrDefault(g => g.Count() > 1);
            if (collision != null)
                return $"Variants {string.Join(" and ", collision.Select(v => $"'{v}'"))} sanitize to the same define " +
                       $"'{collision.Key}'; rename one so they differ in letters or digits.";
            return null;
        }

        /// <summary>
        /// The defines list with every variant define removed and the one for
        /// <paramref name="variant"/> appended, or none without a variant.
        /// </summary>
        public static string[] WithVariantDefine(IReadOnlyList<string> existing, string variant, out bool changed)
        {
            var result = (existing ?? Array.Empty<string>()).Where(d => !IsVariantDefine(d)).ToList();
            var expected = ExpectedDefine(variant);
            if (expected != null)
                result.Add(expected);
            changed = existing == null || !result.SequenceEqual(existing);
            return result.ToArray();
        }

        /// <summary>
        /// True when the profile carries exactly the defines a build with <paramref name="variant"/>
        /// expects, in any order: an Apply puts the variant's own last, and a define added after
        /// them changes nothing for a build.
        /// </summary>
        public static bool HasExpectedDefine(BuildProfile buildProfile, string variant)
        {
            if (buildProfile == null)
                return false;
            var defines = buildProfile.scriptingDefines ?? Array.Empty<string>();
            var expected = WithRuleDefines(defines, variant, ForgeSettings.instance.VariantRules);
            return defines.OrderBy(d => d, StringComparer.Ordinal)
                .SequenceEqual(expected.OrderBy(d => d, StringComparer.Ordinal));
        }

        /// <summary>
        /// Editor iteration: puts the define for <paramref name="variant"/> on the
        /// Build Profile, with the rule's aliases, and saves it,
        /// requesting a script compilation when the profile is active so the
        /// editor domain follows. The rule's development flags are left to builds.
        /// Returns true when the asset changed.
        /// </summary>
        public static bool ApplyOnProfile(BuildProfile buildProfile, string variant)
        {
            if (buildProfile == null) return false;
            var error = ConfigurationError();
            var resolved = Resolve(variant, Configured, out var resolveError);
            error ??= resolveError ?? VariantBuildSettings.ValidationError(buildProfile, RuleFor(resolved));
            if (error != null) throw new InvalidOperationException(error);
            variant = resolved;
            VariantDefineLedger.RequireSaved(buildProfile);

            // Start from the user's own values: the profile as it is now with the
            // previously applied change undone, so edits made in Unity since then
            // are kept. The ledger then records only what this Apply changes.
            var ledger = VariantDefineLedger.instance;
            var definesBefore = buildProfile.scriptingDefines ?? Array.Empty<string>();
            var userDefines = ledger.UserDefines(buildProfile);
            if (ledger.HasEntry(buildProfile))
            {
                // Save the undone profile before the previous record is replaced,
                // so a crash in between never leaves a change nobody recorded.
                ledger.UndoBuildSettings(buildProfile);
                buildProfile.scriptingDefines = userDefines;
                EditorUtility.SetDirty(buildProfile);
                AssetDatabase.SaveAssetIfDirty(buildProfile);
            }

            // Only the defines are written. The rule's development flags never
            // reach editor compilation (the editor gets no DEVELOPMENT_BUILD), and
            // on a committed profile they would reach every machine without this
            // ledger, where builds of other variants inherit them. Builds apply the rule.
            var defines = WithRuleDefines(userDefines, variant, ForgeSettings.instance.VariantRules);
            ledger.Record(buildProfile, userDefines, null, defines, null);

            buildProfile.scriptingDefines = defines;
            EditorUtility.SetDirty(buildProfile);
            AssetDatabase.SaveAssetIfDirty(buildProfile);

            // Compare with the list before the undo: re-applying the same variant
            // changes nothing and must not trigger a recompile.
            if (defines.SequenceEqual(definesBefore))
                return false;
            var expected = ExpectedDefine(variant);
            Debug.Log(expected == null
                ? $"[Build Forge] Removed the variant define from Unity Build Profile '{buildProfile.name}'."
                : $"[Build Forge] Scripting define '{expected}' written to Unity Build Profile '{buildProfile.name}'.");
            BuildProfileDefines.RequestScriptCompilation(buildProfile);
            return true;
        }

        /// <summary>
        /// Editor iteration: strips every variant define (Activate, Revert to
        /// Baseline). Without a record of an Apply here, a variant define takes the
        /// rules' aliases with it (see <see cref="WithoutStrayVariantState"/>).
        /// </summary>
        public static bool StripFromProfile(BuildProfile buildProfile)
        {
            if (buildProfile == null) return false;
            var previous = buildProfile.scriptingDefines;
            if (!VariantDefineLedger.instance.TryRestore(buildProfile, out var restored))
                return WriteDefines(buildProfile, WithoutStrayVariantState(previous, ForgeSettings.instance.VariantRules), null);
            var changed = !(previous ?? Array.Empty<string>()).SequenceEqual(restored);
            if (changed)
                BuildProfileDefines.RequestScriptCompilation(buildProfile);
            return changed;
        }

        /// <summary>Saves <paramref name="defines"/> on the profile when they differ; <paramref name="expected"/> is the variant define, for the log line.</summary>
        static bool WriteDefines(BuildProfile buildProfile, string[] defines, string expected)
        {
            var previous = buildProfile.scriptingDefines ?? Array.Empty<string>();
            var changed = !defines.SequenceEqual(previous);
            if (!changed)
                return false;

            buildProfile.scriptingDefines = defines;
            EditorUtility.SetDirty(buildProfile);
            AssetDatabase.SaveAssetIfDirty(buildProfile);
            Debug.Log(expected == null
                ? $"[Build Forge] Removed {string.Join(", ", previous.Except(defines))} from Unity Build Profile '{buildProfile.name}'."
                : $"[Build Forge] Scripting define '{expected}' written to Unity Build Profile '{buildProfile.name}'.");

            BuildProfileDefines.RequestScriptCompilation(buildProfile);
            return true;
        }

        /// <summary>
        /// Build time: resolves defines before plugins and returns the previous
        /// list for the caller's finally block. Plugins may save assets, so the
        /// runner also persists restored settings after all cleanup hooks.
        /// </summary>
        public static string[] BeginBuild(BuildProfile buildProfile, string variant)
        {
            var previous = buildProfile.scriptingDefines;
            buildProfile.scriptingDefines = WithRuleDefines(VariantDefineLedger.instance.UserDefines(buildProfile), variant,
                ForgeSettings.instance.VariantRules);
            return previous;
        }

        public static void EndBuild(BuildProfile buildProfile, string[] previous)
        {
            if (buildProfile != null && previous != null)
                buildProfile.scriptingDefines = previous;
        }

        public static IReadOnlyList<string> Configured => ForgeSettings.instance.BuildVariants;
    }
}
