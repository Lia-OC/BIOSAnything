using System.Globalization;
using System.Reflection;
using System.Text;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Safety;

namespace BiosStudio.Cli.Commands;

internal static class SetupAndRecipeCommands
{
    public static int RunSetup(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: setup <rom> <list|search|why|tabs|eval|variant|unhide|set-access|set-default|rename|export-setupvar|flash-locks> ...", 1);

        // Also support reversed order: `setup flash-locks <rom>` for user ergonomics
        string romPath = args[0];
        string action = args[1].ToLowerInvariant();
        string[] rest = args.Skip(2).ToArray();
        if (romPath.Equals("flash-locks", StringComparison.OrdinalIgnoreCase))
        {
            romPath = args[1];
            action = "flash-locks";
            rest = args.Skip(2).ToArray();
        }

        var fw = CliRuntime.LoadFirmware(romPath);
        if (fw.Image?.Setup == null)
            return CliRuntime.Fail(opts, $"No Setup menu model parsed for '{romPath}' (family: {fw.Detection.Family}).", 1);

        var setup = fw.Image.Setup;

        // `--variant <id>` selects the active AMD processor-family variant (cpu-rpl / RPL / auto / all) and
        // filters the read-only views (list / search / why). Without it the default unknown/auto view is unchanged.
        var (variantOpt, restFiltered, variantErr) = ExtractVariantOption(rest);
        rest = restFiltered;
        if (variantErr != null)
            return CliRuntime.Fail(opts, variantErr, 2);
        if (variantOpt != null)
        {
            if (setup is not BiosStudio.Engines.Uefi.Hii.UefiSetupModel uefiForVariant)
                return CliRuntime.Fail(opts, "--variant requires a UEFI Setup model.", 1);
            if (!uefiForVariant.SetActiveVariant(variantOpt))
            {
                string known = string.Join(", ", uefiForVariant.Variants.Variants.Select(v => v.Id));
                return CliRuntime.Fail(opts, $"Unknown AMD variant '{variantOpt}'.{(known.Length > 0 ? $" Known: {known} (or auto/all)." : " This image has no AMD per-family variants.")}", 1);
            }
        }

        if (action is "list" or "tabs" or "eval" or "flash-locks" && rest.Length > 0)
        {
            return CliRuntime.Fail(opts,
                CliRuntime.IsOptionToken(rest[0])
                    ? $"Unknown option '{rest[0]}' for 'setup {action}'."
                    : $"Unexpected argument '{rest[0]}' for 'setup {action}'.", 2);
        }

        return action switch
        {
            "list" => RunSetupList(setup, opts),
            "search" => RunSetupSearch(setup, rest, opts),
            "why" => RunSetupWhy(setup, rest, opts),
            "tabs" => RunSetupTabs(setup, opts),
            "eval" => RunSetupEval(setup, opts),
            "variant" => RunSetupVariant(setup, rest, opts),
            "unhide" => RunSetupUnhide(fw, setup, rest, opts),
            "set-access" => RunSetupSetAccess(fw, setup, rest, opts),
            "set-default" => RunSetupSetDefault(fw, setup, rest, opts),
            "rename" => RunSetupRename(fw, setup, rest, opts),
            "export-setupvar" => RunSetupExportVars(fw.Path, setup, rest, opts),
            "flash-locks" => RunSetupFlashLocks(setup, opts),
            _ => UnknownSubcommand("setup", action, opts),
        };
    }

    public static int RunRecipes(string[] args, CliGlobalOptions opts)
    {
        if (args.Length < 2)
            return CliRuntime.Fail(opts, "Usage: recipes <rom> <list|preview <id>|apply <id> <out>> [--param k=v] [--force] [--yes] [--allow-protected-regions] [--json]", 1);

        var fw = CliRuntime.LoadFirmware(args[0]);
        if (fw.Image == null)
            return CliRuntime.Fail(opts, $"No firmware engine recognized '{args[0]}'.", 1);

        string action = args[1].ToLowerInvariant();
        bool showAll = args.Any(a => a.Equals("--all", StringComparison.OrdinalIgnoreCase));
        var (parameters, positional, paramErr) = ExtractParams(args.Skip(2).Where(a => !a.Equals("--all", StringComparison.OrdinalIgnoreCase)).ToArray());
        if (paramErr != null)
            return CliRuntime.Fail(opts, paramErr, 2);
        var recipes = CliRuntime.DiscoverRecipes(showAll ? null : fw.Image.Family);

        if (action == "list")
        {
            if (positional.Length > 0)
            {
                return CliRuntime.Fail(opts,
                    CliRuntime.IsOptionToken(positional[0])
                        ? $"Unknown option '{positional[0]}' for 'recipes list'. Usage: recipes <rom> list [--all] [--json]"
                        : $"Unexpected argument '{positional[0]}' for 'recipes list'.", 2);
            }
            var items = recipes.Select(r =>
            {
                bool sameFamily = r.SupportedFamilies.Count == 0 || r.SupportedFamilies.Contains(fw.Image.Family);
                var p = sameFamily
                    ? r.Preview(fw.Image)
                    : new ModRecipePreview { IsApplicable = false, Summary = $"Targets {string.Join(", ", r.SupportedFamilies)} (loaded image is {fw.Image.Family})." };
                string status = !sameFamily ? "OTHER" : (p.IsApplicable ? "READY" : "N/A");
                return new { r.Id, r.Name, r.Category, r.Description, SameFamily = sameFamily, Status = status, p.IsApplicable, p.RiskLevel, p.Summary };
            })
            .OrderByDescending(x => x.IsApplicable)
            .ThenByDescending(x => x.SameFamily)
            .ThenBy(x => x.Category)
            .ThenBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

            if (opts.Json)
            {
                CliRuntime.WriteJson(items);
                return 0;
            }

            Console.WriteLine($"Available Mod Recipes for {fw.Image.Family} ({items.Count(x => x.IsApplicable)} ready / {items.Count} listed{(showAll ? ", --all" : "")}):");
            foreach (var it in items)
                Console.WriteLine($"  [{it.Status,-5}] {it.Id,-28} ({it.Category}, Risk={it.RiskLevel}) — {it.Name}\n         {it.Summary}");
            return 0;
        }

        if (positional.Length < 1)
            return CliRuntime.Fail(opts, $"Usage: recipes <rom> {action} <recipe-id> [out]", 1);
        if (positional.Length > 1 && action == "preview")
            return CliRuntime.Fail(opts, $"Unexpected argument '{positional[1]}' for 'recipes preview'.", 2);

        var recipe = recipes.FirstOrDefault(r => r.Id.Equals(positional[0], StringComparison.OrdinalIgnoreCase))
                     ?? CliRuntime.DiscoverRecipes().FirstOrDefault(r => r.Id.Equals(positional[0], StringComparison.OrdinalIgnoreCase));
        if (recipe == null)
            return CliRuntime.Fail(opts, $"Recipe '{positional[0]}' not found. Run 'recipes <rom> list' to see available recipes.", 1);

        var paramRecipe = recipe as IParameterizedModRecipe;
        if (paramRecipe == null)
        {
            // QC fix 2026-12-30 (F24): a recipe that declares no parameters must not silently accept --param
            // (the old reflection setter dropped unknown keys and still exited 0).
            if (parameters.Count > 0)
                return CliRuntime.Fail(opts, $"Recipe '{recipe.Id}' does not accept parameters (got: {string.Join(", ", parameters.Keys.Select(k => $"'{k}'"))}).", 2);
            ApplyRecipeParameters(recipe, parameters);
        }
        else if (parameters.Count > 0 && ValidateRecipeParameters(paramRecipe, parameters) is string paramError)
        {
            return CliRuntime.Fail(opts, paramError, 2);
        }

        // QC fix 2026-12-30 (F23): compute the recipe preview once for preview/apply; apply passes its RiskLevel to the
        // --yes policy (previously declaredRisk was always Info, so a Warning/Danger recipe lost its declared risk).
        ModRecipePreview? computedPreview = action is "preview" or "apply"
            ? (paramRecipe != null
                ? paramRecipe.Preview(fw.Image, parameters.Count > 0 ? parameters : null)
                : recipe.Preview(fw.Image))
            : null;

        if (action == "preview")
        {
            var preview = computedPreview!;

            if (opts.Json)
            {
                CliRuntime.WriteJson(new
                {
                    recipe.Id,
                    recipe.Name,
                    Parameters = paramRecipe?.Parameters,
                    AppliedParameters = parameters,
                    preview,
                });
                return 0;
            }

            Console.WriteLine($"Recipe Preview: {recipe.Name} ({recipe.Id})");
            Console.WriteLine($"  Applicable: {preview.IsApplicable} | Risk: {preview.RiskLevel}");
            Console.WriteLine($"  Summary:    {preview.Summary}");
            if (paramRecipe != null && paramRecipe.Parameters.Count > 0)
            {
                Console.WriteLine("  Parameters (--param key=value):");
                foreach (var p in paramRecipe.Parameters)
                {
                    string allowed = p.AllowedValues is { Count: > 0 }
                        ? $" [{string.Join(" | ", p.AllowedValues)}]"
                        : "";
                    string active = parameters.TryGetValue(p.Key, out string? ov) ? $" (override: {ov})" : "";
                    string desc = string.IsNullOrWhiteSpace(p.Description) ? "" : $" — {p.Description}";
                    Console.WriteLine($"    {p.Key} = {p.DefaultValue}{active}{allowed} ({p.Label}){desc}");
                }
            }
            foreach (var step in preview.PlannedSteps) Console.WriteLine($"  - {step}");
            foreach (var w in preview.Warnings) Console.WriteLine($"  [WARN] {w}");
            if (preview.RuntimeCommands.Count > 0)
            {
                Console.WriteLine("  Runtime Commands (zero-flash):");
                foreach (var cmd in preview.RuntimeCommands) Console.WriteLine($"    {cmd}");
            }
            return 0;
        }

        if (action == "apply")
        {
            if (positional.Length < 2)
                return CliRuntime.Fail(opts, "Usage: recipes <rom> apply <recipe-id> <out> [--param k=v] [--force]", 1);
            if (positional.Length > 2)
                return CliRuntime.Fail(opts, $"Unexpected argument '{positional[2]}' for 'recipes apply'.", 2);

            var recResult = paramRecipe != null
                ? paramRecipe.BuildPlan(fw.Image, parameters.Count > 0 ? parameters : null)
                : recipe.BuildPlan(fw.Image);

            // QC fix 2026-12-30 (F28): "already applied / nothing to change" is returned by recipes as Success=false
            // with an empty plan (e.g. re-applying the Z490 BCLK unlock to its own output). Map it to a no-op
            // success (rc 0) like `patch` 0-hit / `ucode` self-swap instead of a failure.
            if (!recResult.Success && IsNoChangeRecipeResult(recResult))
                return WriteRecipeNoOp(recipe, recResult, opts);
            if (!recResult.Success)
                return CliRuntime.Fail(opts, $"Recipe '{recipe.Id}' failed: {recResult.Error ?? recResult.Summary}", 1);
            if (recResult.Plan.IsEmpty)
                return WriteRecipeNoOp(recipe, recResult, opts);

            // QC fix 2026-12-30 (F23): BuildPlan warnings are part of the apply output in text mode, and
            // RuntimeCommands / Warnings are carried in the --json result (they used to be dropped by apply).
            if (!opts.Json)
            {
                foreach (var w in recResult.Warnings) Console.WriteLine($"  [WARN] {w}");
            }
            var applyExtra = new
            {
                RuntimeCommands = recResult.RuntimeCommands,
                RecipeWarnings = recResult.Warnings,
            };

            // QC2-006: recipes apply shares the single guarded write path with every other CLI write
            // (protected-region guard → --yes policy → rebuild → post-write verifier → WriteBuildResult).
            return GuardedApply.Apply(fw, recResult.Plan, positional[1], opts,
                declaredRisk: computedPreview?.RiskLevel ?? SecuritySeverity.Info,
                extraJson: applyExtra,
                afterBuild: _ =>
                {
                    if (!opts.Json && recResult.RuntimeCommands.Count > 0)
                    {
                        Console.WriteLine("Runtime commands:");
                        foreach (var c in recResult.RuntimeCommands) Console.WriteLine($"  {c}");
                    }
                });
        }

        return UnknownSubcommand("recipes", action, opts);
    }

    /// <summary>
    /// QC fix 2026-12-30 (F24): rejects unknown --param keys and values outside a declared AllowedValues list so
    /// typos are refused (exit 2) instead of being silently accepted into appliedParameters.
    /// </summary>
    private static string? ValidateRecipeParameters(IParameterizedModRecipe recipe, Dictionary<string, string> parameters)
    {
        var declared = recipe.Parameters ?? Array.Empty<ModRecipeParameter>();
        foreach (var (key, rawValue) in parameters)
        {
            var p = declared.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (p == null)
            {
                string known = declared.Count > 0 ? string.Join(", ", declared.Select(d => d.Key)) : "(none)";
                return $"unknown parameter '{key}' for recipe '{recipe.Id}' — valid parameters: {known}.";
            }
            if (p.AllowedValues is { Count: > 0 } allowed)
            {
                string val = (rawValue ?? string.Empty).Trim();
                if (val.Length == 0 || !allowed.Any(a => a.Equals(val, StringComparison.OrdinalIgnoreCase)))
                    return $"invalid value '{rawValue}' for parameter '{p.Key}' — allowed: {string.Join(" | ", allowed)}.";
            }
        }
        return null;
    }

    /// <summary>
    /// QC fix 2026-12-30 (F28): true when a failed recipe result really means "already applied / nothing to change"
    /// (empty plan + an already/nothing-to-change message) rather than a real error.
    /// </summary>
    private static bool IsNoChangeRecipeResult(ModRecipeResult result)
    {
        if (result.Success || !result.Plan.IsEmpty) return false;
        string msg = (result.Error ?? "") + " " + (result.Summary ?? "");
        if (string.IsNullOrWhiteSpace(msg)) return false;
        string[] markers =
        {
            "nothing to change", "nothing changed", "nothing to do", "no changes",
            "already unlocked", "already applied", "already carry", "already match",
            "already visible", "already enabled", "already disabled", "already set",
            "already has", "already up to date", "was already", "were already",
        };
        return markers.Any(m => msg.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>QC fix 2026-12-30 (F28): no-op success document for an already-applied recipe (nothing written).</summary>
    private static int WriteRecipeNoOp(IModRecipe recipe, ModRecipeResult result, CliGlobalOptions opts)
    {
        string msg = !string.IsNullOrWhiteSpace(result.Error)
            ? result.Error!
            : (string.IsNullOrWhiteSpace(result.Summary) ? "nothing to change" : result.Summary);
        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Success = true,
                NoOp = true,
                RecipeId = recipe.Id,
                Summary = msg,
                RuntimeCommands = result.RuntimeCommands,
                RecipeWarnings = result.Warnings,
                ExitCode = 0,
            });
        }
        else
        {
            Console.WriteLine($"Recipe '{recipe.Id}': {msg} (no changes — nothing written)");
            foreach (var w in result.Warnings) Console.WriteLine($"  [WARN] {w}");
            foreach (var c in result.RuntimeCommands) Console.WriteLine($"  {c}");
        }
        return 0;
    }

    private static int RunSetupList(ISetupModel setup, CliGlobalOptions opts)
    {
        var formsView = FormsView(setup);
        var questionsView = QuestionsView(setup);
        var uefi = setup as BiosStudio.Engines.Uefi.Hii.UefiSetupModel;
        string? activeVariant = uefi?.ActiveVariantId;

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                setup.Family,
                setup.SourceDescription,
                ActiveVariant = activeVariant,
                MenuEntries = setup.MenuEntries,
                Forms = formsView.Select(f => new
                {
                    f.FormId,
                    f.Title,
                    f.AccessLevel,
                    f.Visibility,
                    f.EvalSummary,
                    QuestionCount = f.Questions.Count,
                }),
                TotalQuestions = questionsView.Count,
                TotalSuppressions = setup.Suppressions.Count,
            });
            return 0;
        }

        Console.WriteLine($"Setup Model: {setup.SourceDescription} ({setup.Family})");
        Console.WriteLine($"  Forms: {formsView.Count}, Questions: {questionsView.Count}, Suppressions: {setup.Suppressions.Count}");
        if (activeVariant != null && uefi != null)
            Console.WriteLine($"  AMD variant filter: {activeVariant} ({uefi.Variants.ActiveVariantLabel}) — shared/untagged questions kept");
        foreach (var form in formsView)
        {
            string vis = form.Visibility == SetupVisibility.Normal ? "" : $" [{form.Visibility}]";
            Console.WriteLine($"  Form 0x{form.FormId:X4}: {form.Title} ({form.Questions.Count} items, Access={form.AccessLevel}){vis}");
            foreach (var q in form.Questions.Take(25))
            {
                string qVis = q.Visibility == SetupVisibility.Normal ? "" : $" [{q.Visibility}]";
                string def = q.OptimalDefault.HasValue ? $" Opt=0x{q.OptimalDefault.Value:X}" : "";
                Console.WriteLine($"    - {q.Id} (QID=0x{q.QuestionId:X4}) [{q.Kind}] {q.Name}{def} Access={q.AccessLevel}{qVis}");
            }
            if (form.Questions.Count > 25)
                Console.WriteLine($"    ... (+{form.Questions.Count - 25} more items)");
        }
        return 0;
    }

    private static int RunSetupSearch(ISetupModel setup, string[] rest, CliGlobalOptions opts)
    {
        if (rest.Length < 1)
            return CliRuntime.Fail(opts, "Usage: setup <rom> search <query> [--variant <id>]", 1);
        // QC fix 2026-12-30 (F26): an unknown option in the query slot used to be searched as a literal string (exit 0).
        if (CliRuntime.IsOptionToken(rest[0]))
        {
            return CliRuntime.Fail(opts,
                $"Unknown option '{rest[0]}' for 'setup search'. Usage: setup <rom> search <query> [--variant <id>]", 2);
        }
        if (rest.Length > 1)
        {
            return CliRuntime.Fail(opts,
                CliRuntime.IsOptionToken(rest[1])
                    ? $"Unknown option '{rest[1]}' for 'setup search'. Usage: setup <rom> search <query> [--variant <id>]"
                    : $"Unexpected argument '{rest[1]}' for 'setup search'. Usage: setup <rom> search <query> [--variant <id>]", 2);
        }

        string q = rest[0];
        var hits = QuestionsView(setup).Where(x =>
            x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            x.Help.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            x.Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            (x.VarRef?.VarStoreName.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        var uefi = setup as BiosStudio.Engines.Uefi.Hii.UefiSetupModel;

        if (opts.Json)
        {
            CliRuntime.WriteJson(hits.Select(x => new
            {
                x.Id,
                x.QuestionId,
                x.Kind,
                x.Name,
                x.Help,
                Form = x.ParentForm?.Title,
                x.AccessLevel,
                x.Visibility,
                x.OptimalDefault,
                x.FailsafeDefault,
                x.MinValue,
                x.MaxValue,
                x.Step,
                x.VarRef,
                Variant = uefi?.Variants.VariantIdOf(x),
                EvalSuppressedNow = x.EvalSuppressedNow,
                EvalGrayedNow = x.EvalGrayedNow,
                EvalDisabledAtBoot = x.EvalDisabledAtBoot,
                EvalLinkHidden = x.EvalLinkHidden,
                EvalAccessHidden = x.EvalAccessHidden,
                EvalUncertain = x.EvalUncertain,
                EvalSummary = x.EvalSummary,
                EvalWhy = x.EvalWhy,
                Options = x.Options.Select(o => new { o.Text, o.Value, o.IsOptimalDefault }).ToList(),
            }));
            return 0;
        }

        Console.WriteLine($"Found {hits.Count} setup item(s) matching '{q}':");
        foreach (var x in hits)
        {
            string varInfo = x.VarRef != null ? $" [{x.VarRef.VarStoreName}+0x{x.VarRef.ByteOffset:X}]" : "";
            Console.WriteLine($"  {x.Id} (0x{x.QuestionId:X4}) [{x.Kind}] {x.Name} | Form={x.ParentForm?.Title ?? "-"} | Access={x.AccessLevel} | Vis={x.Visibility}{varInfo}");
            if (x.Options.Count > 0)
                Console.WriteLine($"      Options: {string.Join(", ", x.Options.Select(o => $"{o.Text}=0x{o.Value:X}{(o.IsOptimalDefault ? "*" : "")}"))}");
            else if (x.MinValue.HasValue || x.MaxValue.HasValue)
                Console.WriteLine($"      Range: {x.MinValue}..{x.MaxValue} step {x.Step}");
        }
        return 0;
    }

    private static int RunSetupWhy(ISetupModel setup, string[] rest, CliGlobalOptions opts)
    {
        if (rest.Length > 1)
        {
            return CliRuntime.Fail(opts,
                CliRuntime.IsOptionToken(rest[1])
                    ? $"Unknown option '{rest[1]}' for 'setup why'. Usage: setup <rom> why [<q-id>] [--variant <id>]"
                    : $"Unexpected argument '{rest[1]}' for 'setup why'. Usage: setup <rom> why [<q-id>] [--variant <id>]", 2);
        }
        if (rest.Length == 0)
        {
            var suppressed = QuestionsView(setup).Where(q => q.Visibility != SetupVisibility.Normal || q.Suppressions.Count > 0).ToList();
            if (opts.Json)
            {
                CliRuntime.WriteJson(suppressed.Select(q => new
                {
                    q.Id, q.QuestionId, q.Name, q.Visibility,
                    Suppressions = q.Suppressions.Select(s => new { s.Effect, s.Active, s.CanToggle, s.StartOffset, s.EndOffset, s.ConditionSummary }).ToList(),
                    q.EvalSuppressedNow, q.EvalGrayedNow, q.EvalDisabledAtBoot, q.EvalLinkHidden, q.EvalUncertain,
                    q.EvalSummary, q.EvalWhy,
                }));
                return 0;
            }
            Console.WriteLine($"Suppressed/Locked Setup Items ({suppressed.Count}):");
            foreach (var q in suppressed.Take(200))
                Console.WriteLine($"  {q.Id} (0x{q.QuestionId:X4}) {q.Name} [{q.Visibility}] — {string.Join("; ", q.Suppressions.Select(s => s.ConditionSummary))}");
            if (suppressed.Count > 200)
                Console.WriteLine($"  … and {suppressed.Count - 200} more (use --json for the full list).");
            return 0;
        }

        var item = FindQuestion(setup, rest[0], QuestionsView(setup));
        if (item == null)
            return CliRuntime.Fail(opts, $"Setup question '{rest[0]}' not found.", 1);
        var uefi = setup as BiosStudio.Engines.Uefi.Hii.UefiSetupModel;

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                item.Id, item.QuestionId, item.Name, item.AccessLevel, item.Visibility,
                Suppressions = item.Suppressions.Select(s => new { s.Effect, s.Active, s.CanToggle, s.StartOffset, s.EndOffset, s.ConditionSummary }).ToList(),
                Variant = uefi?.Variants.VariantIdOf(item),
                item.EvalSuppressedNow, item.EvalGrayedNow, item.EvalDisabledAtBoot, item.EvalLinkHidden,
                item.EvalAccessHidden, item.EvalUncertain, item.EvalSummary, item.EvalWhy,
            });
            return 0;
        }

        Console.WriteLine($"Visibility Analysis for {item.Name} ({item.Id}, QID=0x{item.QuestionId:X4}):");
        Console.WriteLine($"  AccessLevel: {item.AccessLevel}");
        Console.WriteLine($"  Visibility:  {item.Visibility}");
        string? variantTag = uefi?.Variants.VariantIdOf(item);
        if (variantTag != null) Console.WriteLine($"  Variant:     {variantTag}");
        if (!string.IsNullOrEmpty(item.EvalSummary))
        {
            Console.WriteLine($"  Evaluated:   {item.EvalSummary} (suppressedNow={item.EvalSuppressedNow}, grayedNow={item.EvalGrayedNow}, disabledAtBoot={item.EvalDisabledAtBoot}, linkHidden={item.EvalLinkHidden}, accessHidden={item.EvalAccessHidden}, uncertain={item.EvalUncertain})");
            if (!string.IsNullOrEmpty(item.EvalWhy)) Console.WriteLine($"  EvaluatedWhy: {item.EvalWhy}");
        }
        if (item.Suppressions.Count == 0)
            Console.WriteLine("  No enclosing SuppressIf / GrayOutIf / DisableIf conditions.");
        foreach (var s in item.Suppressions)
            Console.WriteLine($"  - [{s.Effect}] Active={s.Active} CanToggle={s.CanToggle} @ 0x{s.StartOffset:X}..0x{s.EndOffset:X}: {s.ConditionSummary}");
        return 0;
    }

    /// <summary>`setup &lt;rom&gt; tabs [--json]` — AMITSE/$SPF root menu in display order with provenance.</summary>
    private static int RunSetupTabs(ISetupModel setup, CliGlobalOptions opts)
    {
        if (setup is not BiosStudio.Engines.Uefi.Hii.UefiSetupModel uefi)
            return CliRuntime.Fail(opts, "Root-menu tabs are only available for UEFI setup models (AMITSE B1DA0ADF / $SPF form-set table).", 1);
        var rm = uefi.RootMenu;
        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                Method = rm.Method,
                rm.MethodName,
                Tabs = rm.Entries.Select((e, i) => new
                {
                    Order = i + 1,
                    e.FormTitle,
                    e.FormId,
                    e.FormSetGuid,
                    e.Source,
                    e.ModuleGuid,
                    e.SectionIndex,
                    e.EntryOffset,
                }),
                Excluded = rm.Excluded.Select(e => new { e.FormTitle, e.FormId, e.FormSetGuid, e.Source, e.ModuleGuid, e.EntryOffset }),
                NotInOrderList = rm.NotInOrderList.Select(e => new { e.FormTitle, e.FormId, e.FormSetGuid, e.Source }),
                RunCount = rm.Runs.Count,
                Runs = rm.Runs.Select(r => new { r.ModuleGuid, r.SectionIndex, r.Offset, Records = r.Records.Count }),
            });
            return 0;
        }

        Console.WriteLine($"Root Menu Tabs (AMITSE/$SPF) for {setup.SourceDescription}:");
        Console.WriteLine($"  Method: {rm.MethodName} | tabs: {rm.Entries.Count} | runs: {rm.Runs.Count} | excluded pages: {rm.Excluded.Count}");
        Console.WriteLine($"  {"#",-3} {"Tab",-22} {"Form",-6} {"Form set GUID",-38} {"Evidence",-26} {"Source"}");
        int n = 0;
        foreach (var e in rm.Entries)
        {
            n++;
            string host = e.ModuleGuid == Guid.Empty
                ? (e.Source == "setupdata-order" ? "$SPF form-set table" : "form packages")
                : $"{HostName(e.ModuleGuid)} sec{e.SectionIndex} @0x{e.EntryOffset:X}";
            Console.WriteLine($"  {n,-3} {Clip(e.FormTitle, 22),-22} 0x{e.FormId:X4} {(e.FormSetGuid.ToString()),-38} {host,-26} {e.Source}");
        }
        foreach (var e in rm.NotInOrderList)
            Console.WriteLine($"  [not in order list] {Clip(e.FormTitle, 22),-22} 0x{e.FormId:X4} {e.FormSetGuid} ({e.Source})");
        if (rm.Excluded.Count > 0)
            Console.WriteLine($"  Excluded records: {string.Join(", ", rm.Excluded.Select(e => $"{e.FormTitle} (0x{e.FormId:X4})"))}");
        return 0;
    }

    /// <summary>`setup &lt;rom&gt; eval [--json]` — static vs evaluated visibility counts on the defaults snapshot.</summary>
    private static int RunSetupEval(ISetupModel setup, CliGlobalOptions opts)
    {
        var qs = setup.AllQuestions;
        var fs = setup.Forms;
        int St(SetupVisibility v, SetupVisibility bit) => qs.Count(q => (q.Visibility & bit) != 0);
        var summary = new
        {
            setup.SourceDescription,
            Snapshot = "as-shipped defaults (no runtime NVRAM)",
            Questions = new
            {
                Total = qs.Count,
                StaticSuppressed = St(0, SetupVisibility.Suppressed),
                StaticGrayedOut = St(0, SetupVisibility.GrayedOut),
                StaticDisabled = St(0, SetupVisibility.Disabled),
                SuppressedNow = qs.Count(q => q.EvalSuppressedNow),
                GrayedNow = qs.Count(q => q.EvalGrayedNow),
                DisabledAtBoot = qs.Count(q => q.EvalDisabledAtBoot),
                LinkHidden = qs.Count(q => q.EvalLinkHidden),
                AccessHidden = qs.Count(q => q.EvalAccessHidden),
                Uncertain = qs.Count(q => q.EvalUncertain),
                VisibleNow = qs.Count(q => !(q.EvalSuppressedNow || q.EvalDisabledAtBoot || q.EvalLinkHidden || q.EvalAccessHidden)),
            },
            Forms = new
            {
                Total = fs.Count,
                StaticSuppressed = fs.Count(f => (f.Visibility & SetupVisibility.Suppressed) != 0),
                StaticGrayedOut = fs.Count(f => (f.Visibility & SetupVisibility.GrayedOut) != 0),
                StaticDisabled = fs.Count(f => (f.Visibility & SetupVisibility.Disabled) != 0),
                SuppressedNow = fs.Count(f => f.EvalSuppressedNow),
                GrayedNow = fs.Count(f => f.EvalGrayedNow),
                DisabledAtBoot = fs.Count(f => f.EvalDisabledAtBoot),
                Uncertain = fs.Count(f => f.EvalUncertain),
                VisibleNow = fs.Count(f => !(f.EvalSuppressedNow || f.EvalDisabledAtBoot)),
            },
        };
        if (opts.Json) { CliRuntime.WriteJson(summary); return 0; }
        var q = summary.Questions;
        var f = summary.Forms;
        Console.WriteLine($"Visibility evaluation for {setup.SourceDescription}");
        Console.WriteLine($"  Snapshot: as-shipped defaults (no runtime NVRAM; Uncertain = condition cannot be decided from this image)");
        Console.WriteLine($"  Questions ({q.Total}): static suppressed={q.StaticSuppressed} grayed={q.StaticGrayedOut} disabled={q.StaticDisabled}");
        Console.WriteLine($"    evaluated: suppressedNow={q.SuppressedNow} grayedNow={q.GrayedNow} disabledAtBoot={q.DisabledAtBoot} linkHidden={q.LinkHidden} accessHidden={q.AccessHidden} uncertain={q.Uncertain} visibleNow={q.VisibleNow}");
        Console.WriteLine($"  Forms ({f.Total}): static suppressed={f.StaticSuppressed} grayed={f.StaticGrayedOut} disabled={f.StaticDisabled}");
        Console.WriteLine($"    evaluated: suppressedNow={f.SuppressedNow} grayedNow={f.GrayedNow} disabledAtBoot={f.DisabledAtBoot} uncertain={f.Uncertain} visibleNow={f.VisibleNow}");
        return 0;
    }

    /// <summary>`setup &lt;rom&gt; variant [list] [--json]` or `variant &lt;id|cpuId&gt;` — AMD per-family variant model.</summary>
    private static int RunSetupVariant(ISetupModel setup, string[] rest, CliGlobalOptions opts)
    {
        if (setup is not BiosStudio.Engines.Uefi.Hii.UefiSetupModel uefi)
            return CliRuntime.Fail(opts, "AMD variants are only available for UEFI setup models.", 1);
        var vm = uefi.Variants;
        if (rest.Length > 1)
            return CliRuntime.Fail(opts, $"Unexpected argument '{rest[1]}' for 'setup variant'. Usage: setup <rom> variant [list|<id>|cpu:<id>] [--variant <id>]", 2);
        if (rest.Length == 1 && CliRuntime.IsOptionToken(rest[0]))
            return CliRuntime.Fail(opts, $"Unknown option '{rest[0]}' for 'setup variant'.", 2);

        if (rest.Length > 0 && !rest[0].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            string arg = rest[0];
            bool ok;
            string msg;
            if (arg.StartsWith("cpu:", StringComparison.OrdinalIgnoreCase) && TryParseInt64(arg[4..], out long cpuId))
            {
                ok = vm.SetActiveVariantForCpuId((int)cpuId);
                msg = $"Active AMD variant for CPUID 0x{cpuId:X}: {vm.ActiveVariantId ?? "(none matched)"}";
            }
            else
            {
                ok = uefi.SetActiveVariant(arg);
                msg = ok
                    ? (vm.ActiveVariantId == null ? "Active AMD variant: auto (all families shown)" : $"Active AMD variant: {vm.ActiveVariantId} — {vm.ActiveVariantLabel}")
                    : $"Unknown AMD variant '{arg}'.";
            }
            if (!ok)
                return CliRuntime.Fail(opts, msg, 1);
            if (opts.Json) { CliRuntime.WriteJson(new { vm.ActiveVariantId, vm.ActiveVariantLabel, vm.IsAuto }); return 0; }
            Console.WriteLine(msg);
            if (vm.ActiveVariantId != null)
                Console.WriteLine($"  Active-family view: {QuestionsInVariant(uefi, vm.ActiveVariantId)} of {setup.AllQuestions.Count} questions, {FormsInVariant(uefi, vm.ActiveVariantId)} of {setup.Forms.Count} forms.");
            return 0;
        }

        var rows = vm.Variants.Select(v => new
        {
            v.Id,
            v.Code,
            v.Label,
            CpuFamilies = v.CpuFamilies,
            v.VarStoreNames,
            Modules = v.Modules,
            Packages = v.Packages.Select(p => $"0x{p:X}").ToList(),
            FormSetGuids = v.FormSetGuids,
            Forms = FormsInVariant(uefi, v.Id),
            Questions = QuestionsInVariant(uefi, v.Id),
        }).ToList();

        if (opts.Json)
        {
            CliRuntime.WriteJson(new
            {
                vm.ActiveVariantId,
                vm.ActiveVariantLabel,
                IsAuto = vm.IsAuto,
                Variants = rows,
                Copies = vm.Copies.Select(c => new { FirstPackage = $"0x{c.FirstPackage:X}", Copies = c.Copies.Select(p => $"0x{p:X}").ToList() }),
            });
            return 0;
        }

        if (rows.Count == 0)
        {
            Console.WriteLine("No AMD per-family variants in this image (no AmdSetupRPL/PHX/STXKRK or AodSetup* stores / CbsSetupDxe* modules).");
            return 0;
        }
        Console.WriteLine($"AMD variant model for {setup.SourceDescription}:");
        Console.WriteLine($"  Variants: {rows.Count} | byte-identical copy groups: {vm.Copies.Count} | active: {(vm.IsAuto ? "auto (all families shown)" : vm.ActiveVariantId)}");
        Console.WriteLine($"  {"Id",-14} {"Code",-8} {"Forms",-5} {"Questions",-9} {"VarStores",-40} Label");
        foreach (var r in rows)
            Console.WriteLine($"  {r.Id,-14} {r.Code,-8} {r.Forms,-5} {r.Questions,-9} {Clip(string.Join(", ", r.VarStoreNames), 40),-40} {r.Label}");
        foreach (var c in vm.Copies)
            Console.WriteLine($"  copy: 0x{c.FirstPackage:X} <- {string.Join(", ", c.Copies.Select(p => $"0x{p:X}"))} (dropped from the merged model)");
        Console.WriteLine("  Use `setup <rom> list|search|why --variant <id>` (or <code> / auto / all) to filter to one processor family.");
        return 0;
    }

    private static int QuestionsInVariant(BiosStudio.Engines.Uefi.Hii.UefiSetupModel model, string variantId) =>
        model.AllQuestions.Count(q =>
        {
            string? tag = model.Variants.VariantIdOf(q);
            return tag == null || tag.Equals(variantId, StringComparison.OrdinalIgnoreCase);
        });

    private static int FormsInVariant(BiosStudio.Engines.Uefi.Hii.UefiSetupModel model, string variantId) =>
        model.Forms.Count(f =>
        {
            string? tag = model.Variants.VariantIdOfForm(f);
            return tag == null || tag.Equals(variantId, StringComparison.OrdinalIgnoreCase);
        });

    private static string HostName(Guid moduleGuid)
    {
        if (moduleGuid == new Guid("B1DA0ADF-4F77-4070-A88E-BFFE1C60529A")) return "AMITSE";
        if (moduleGuid == new Guid("A2DF5376-2846-4837-B6A2-0B0D7B8B6B9C")) return "EsaFull";
        return moduleGuid.ToString("D");
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private static (string? Variant, string[] Args, string? Error) ExtractVariantOption(string[] args)
    {
        string? variant = null;
        var keep = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--variant", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || CliRuntime.IsOptionToken(args[i + 1]))
                    return (null, keep.ToArray(), "--variant requires a value (variant id, cpu:<id>, auto or all).");
                variant = args[++i];
                continue;
            }
            if (a.StartsWith("--variant=", StringComparison.OrdinalIgnoreCase))
            {
                variant = a[10..];
                if (string.IsNullOrEmpty(variant))
                    return (null, keep.ToArray(), "--variant requires a value (variant id, cpu:<id>, auto or all).");
                continue;
            }
            keep.Add(a);
        }
        return (variant, keep.ToArray(), null);
    }

    private static IReadOnlyList<SetupForm> FormsView(ISetupModel setup)
    {
        if (setup is BiosStudio.Engines.Uefi.Hii.UefiSetupModel uefi && uefi.ActiveVariantId != null)
            return uefi.Variants.FilterForms(setup.Forms).ToList();
        return setup.Forms;
    }

    private static IReadOnlyList<SetupQuestion> QuestionsView(ISetupModel setup)
    {
        if (setup is BiosStudio.Engines.Uefi.Hii.UefiSetupModel uefi && uefi.ActiveVariantId != null)
            return uefi.Variants.FilterQuestions(setup.AllQuestions).ToList();
        return setup.AllQuestions;
    }

    private static int RunSetupUnhide(LoadedFirmware fw, ISetupModel setup, string[] rest, CliGlobalOptions opts)
    {
        if (rest.Length < 2)
            return CliRuntime.Fail(opts, "Usage: setup <rom> unhide <q-id|all> <out> [--force] [--yes]", 1);
        if (rest.Length > 2)
            return CliRuntime.Fail(opts, $"Unexpected argument '{rest[2]}' for 'setup unhide'. Usage: setup <rom> unhide <q-id|all> <out> [--force] [--yes]", 2);

        int changed = 0;
        if (rest[0].Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var s in setup.Suppressions)
            {
                if (s.Active && s.CanToggle && setup.SetSuppressionActive(s, false, out _))
                    changed++;
            }
            foreach (var q in setup.AllQuestions)
            {
                if (q.AccessLevel != SetupAccessLevel.User && setup.SetAccessLevel(q, SetupAccessLevel.User, out _))
                    changed++;
            }
        }
        else
        {
            var q = FindQuestion(setup, rest[0]);
            if (q == null)
                return CliRuntime.Fail(opts, $"Setup question '{rest[0]}' not found.", 1);
            foreach (var s in q.Suppressions)
            {
                if (s.Active && setup.SetSuppressionActive(s, false, out _))
                    changed++;
            }
            if (q.AccessLevel != SetupAccessLevel.User && setup.SetAccessLevel(q, SetupAccessLevel.User, out _))
                changed++;
        }

        var plan = BuildSetupEditPlan(fw.Image!, setup, opts, $"Unhide setup items ({changed} change(s))");
        return ApplySetupEdit(fw, setup, plan, rest[1], opts);
    }

    private static int RunSetupSetAccess(LoadedFirmware fw, ISetupModel setup, string[] rest, CliGlobalOptions opts)
    {
        if (rest.Length < 3)
            return CliRuntime.Fail(opts, "Usage: setup <rom> set-access <q-id> <Default|User|Supervisor|Oem|Hidden> <out> [--force] [--yes]", 1);
        if (rest.Length > 3)
            return CliRuntime.Fail(opts, $"Unexpected argument '{rest[3]}' for 'setup set-access'.", 2);

        var q = FindQuestion(setup, rest[0]);
        if (q == null)
            return CliRuntime.Fail(opts, $"Setup question '{rest[0]}' not found.", 1);

        // Names only: Enum.TryParse accepts numeric strings ("7", "1") which silently map to undefined / wrong levels.
        if (!Enum.GetNames<SetupAccessLevel>().Any(n => n.Equals(rest[1], StringComparison.OrdinalIgnoreCase)) ||
            !Enum.TryParse<SetupAccessLevel>(rest[1], ignoreCase: true, out var level))
        {
            return CliRuntime.Fail(opts, $"Invalid access level '{rest[1]}'. Valid: Default, User, Supervisor, Oem, Hidden.", 1);
        }

        if (!setup.SetAccessLevel(q, level, out string msg))
            return CliRuntime.Fail(opts, $"Failed to set access level: {msg}", 1);

        var plan = BuildSetupEditPlan(fw.Image!, setup, opts, msg);
        return ApplySetupEdit(fw, setup, plan, rest[2], opts);
    }

    private static int RunSetupSetDefault(LoadedFirmware fw, ISetupModel setup, string[] rest, CliGlobalOptions opts)
    {
        if (rest.Length < 4)
            return CliRuntime.Fail(opts, "Usage: setup <rom> set-default <q-id> <failsafe|optimal> <val> <out> [--force] [--yes]", 1);
        if (rest.Length > 4)
            return CliRuntime.Fail(opts, $"Unexpected argument '{rest[4]}' for 'setup set-default'.", 2);

        var q = FindQuestion(setup, rest[0]);
        if (q == null)
            return CliRuntime.Fail(opts, $"Setup question '{rest[0]}' not found.", 1);

        if (!rest[1].Equals("optimal", StringComparison.OrdinalIgnoreCase) && !rest[1].Equals("failsafe", StringComparison.OrdinalIgnoreCase))
            return CliRuntime.Fail(opts, "Default kind must be 'optimal' or 'failsafe'.", 1);

        if (!TryResolveDefaultValue(q, rest[2], out long val, out string? valueErr))
            return CliRuntime.Fail(opts, valueErr!, 1);

        bool ok;
        string msg;
        if (rest[1].Equals("optimal", StringComparison.OrdinalIgnoreCase))
            ok = setup.SetOptimalDefault(q, val, out msg);
        else
            ok = setup.SetFailsafeDefault(q, val, out msg);

        if (!ok)
            return CliRuntime.Fail(opts, $"Failed to set default: {msg}", 1);

        var plan = BuildSetupEditPlan(fw.Image!, setup, opts, msg);
        return ApplySetupEdit(fw, setup, plan, rest[3], opts);
    }

    /// <summary>
    /// Validates a default value against the question model before it reaches the engine: OneOf questions accept only
    /// a declared option value (or its label text, case-insensitive); Numeric questions must respect Min/Max/Step;
    /// negative values are rejected unless the domain explicitly allows them. The model used to silently truncate
    /// out-of-domain values (e.g. 999 on a 1-byte OneOf question became 0xE7).
    /// </summary>
    private static bool TryResolveDefaultValue(SetupQuestion q, string text, out long value, out string? error)
    {
        error = null;
        bool numeric = TryParseInt64(text, out value);

        if (q.Kind == SetupQuestionKind.OneOf && q.Options.Count > 0)
        {
            var byText = q.Options.FirstOrDefault(o => o.Text.Equals(text, StringComparison.OrdinalIgnoreCase));
            if (byText != null)
            {
                value = byText.Value;
                return true;
            }
            if (numeric)
            {
                long numericValue = value;
                if (q.Options.Any(o => o.Value == numericValue))
                    return true;
            }
            string allowed = string.Join(", ", q.Options.Select(o => $"{o.Text}={o.Value}"));
            error = $"Value '{text}' is not an allowed option for '{q.Name}'. Allowed: {allowed}.";
            return false;
        }

        if (!numeric)
        {
            error = $"Invalid numeric value '{text}' (use decimal or 0x hex).";
            return false;
        }

        if (q.MinValue.HasValue && value < q.MinValue.Value)
        {
            error = $"Value {value} is below the minimum {q.MinValue.Value} for '{q.Name}'.";
            return false;
        }
        if (q.MaxValue.HasValue && value > q.MaxValue.Value)
        {
            error = $"Value {value} is above the maximum {q.MaxValue.Value} for '{q.Name}'.";
            return false;
        }
        if (q.Step is > 0)
        {
            long origin = q.MinValue ?? 0;
            if (((value - origin) % q.Step.Value) != 0)
            {
                error = $"Value {value} is not on the step grid (step {q.Step.Value}, offset {origin}) for '{q.Name}'.";
                return false;
            }
        }
        if (value < 0 && !(q.MinValue.HasValue && q.MinValue.Value < 0))
        {
            error = $"Negative value {value} is not allowed for '{q.Name}'.";
            return false;
        }
        int bits = q.VarRef?.BitWidth ?? 0;
        if (bits > 0 && bits < 63 && value >= 0 && value > ((1L << bits) - 1))
        {
            error = $"Value {value} does not fit the {bits}-bit storage of '{q.Name}' (max {(1L << bits) - 1}).";
            return false;
        }
        return true;
    }

    private static int RunSetupRename(LoadedFirmware fw, ISetupModel setup, string[] rest, CliGlobalOptions opts)
    {
        if (rest.Length < 3)
            return CliRuntime.Fail(opts, "Usage: setup <rom> rename <q-id> <new-prompt> <out> [--force] [--yes]", 1);
        if (rest.Length > 3)
            return CliRuntime.Fail(opts, $"Unexpected argument '{rest[3]}' for 'setup rename'.", 2);

        var q = FindQuestion(setup, rest[0]);
        if (q == null)
            return CliRuntime.Fail(opts, $"Setup question '{rest[0]}' not found.", 1);

        if (!setup.RenameString(q.PromptStringId, rest[1], out string msg))
            return CliRuntime.Fail(opts, $"Rename failed: {msg}", 1);

        var plan = BuildSetupEditPlan(fw.Image!, setup, opts, msg);
        return ApplySetupEdit(fw, setup, plan, rest[2], opts);
    }

    /// <summary>
    /// QC2-006: writes a Setup edit through the shared guarded path. Legacy AMIBIOS8 Setup edits rewrite modules
    /// 0x1B/0x21 through the legacy rebuild, which may relocate the whole module chain (ZeroShiftGapMode=False), so an
    /// intended-range post-write verify would report the relocation as stray bytes; the legacy engine's own checks
    /// (module re-parse, $BCS BootBlock checksum) stay in the verification block.
    /// </summary>
    private static int ApplySetupEdit(LoadedFirmware fw, ISetupModel setup, FirmwarePatchPlan plan, string outPath, CliGlobalOptions opts)
    {
        bool legacy = setup is BiosStudio.Engines.Legacy.AmiLegacy.AmiLegacySetupModel;
        if (legacy && !opts.Json && opts.VerifyOutput)
            Console.WriteLine("  [INFO] post-write intended-range verify is skipped for legacy AMIBIOS8 Setup rewrites (the legacy rebuild may relocate modules; module re-parse and $BCS checks still run).");
        return GuardedApply.Apply(fw, plan, outPath, opts, verifyAfterWrite: !legacy);
    }

    /// <summary>
    /// QC2-006: compiles the Setup model's pending edits into the <see cref="FirmwarePatchPlan"/> the protected-region
    /// guard, the risk-confirmation policy and the post-write verifier inspect. The UEFI engine used to compile
    /// these operations internally inside <c>UefiFirmwareImage.Rebuild</c> (when handed an empty plan), so the CLI
    /// could not see whether a `setup` edit was a default rewrite, a SetupData/AMITSE rewrite or NVRAM dual-sync.
    /// </summary>
    private static FirmwarePatchPlan BuildSetupEditPlan(IFirmwareImage image, ISetupModel setup, CliGlobalOptions opts, string? note)
    {
        FirmwarePatchPlan plan;
        if (setup is BiosStudio.Engines.Uefi.Hii.UefiSetupModel uefiSetup && uefiSetup.PendingEdits.Count > 0)
            plan = uefiSetup.BuildPatchPlan();
        else
            plan = new FirmwarePatchPlan();

        plan.AllowProtectedRangeOverride = opts.Force || opts.AllowProtectedRegions;
        if (!string.IsNullOrEmpty(note)) plan.Notes.Add(note);

        // Legacy AMIBIOS8 setup models keep their edits on the model itself (modules 0x1B SLAB / 0x21 strings)
        // instead of a plan. Declare the module rewrite (UpdateSetupDefaults is ignored by the legacy rebuild) so
        // the guard / confirmation policy / verifier see the intended range instead of an empty plan.
        if (plan.IsEmpty && setup is BiosStudio.Engines.Legacy.AmiLegacy.AmiLegacySetupModel legacy
            && (legacy.Has1BEdits || legacy.Has21Edits))
        {
            var nodes = new List<FirmwareNode>();
            Wave6Commands.CollectAllNodes(image.RootNode, nodes);
            foreach (var n in nodes)
            {
                if (n.Kind != FirmwareNodeKind.LegacyModule || n.EngineTag is not BiosStudio.Engines.Legacy.AmiLegacy.AmiModuleEntry mod)
                    continue;
                bool touched = (mod.ModuleId == 0x1B && legacy.Has1BEdits) || (mod.ModuleId == 0x21 && legacy.Has21Edits);
                if (!touched) continue;
                int slot = mod.AllocatedSlotLength > 0 ? mod.AllocatedSlotLength : (int)n.Length + n.HeaderLength;
                if (slot <= 0 || mod.RomOffset < 0) continue;
                plan.Operations.Add(new PatchOperation
                {
                    Kind = PatchOperationKind.UpdateSetupDefaults,
                    Offset = mod.RomOffset,
                    NewBytes = new byte[slot],
                    Description = $"Legacy Setup module 0x{mod.ModuleId:X2} rewrite (SLAB/string table)",
                });
            }
        }

        return plan;
    }

    private static int RunSetupExportVars(string romPath, ISetupModel setup, string[] rest, CliGlobalOptions opts)
    {
        // BUG-07c fix: accept both positional <outPath> AND --out <outPath> / -o <outPath>; reject stray unknown flags.
        string? outPath = null;
        for (int i = 0; i < rest.Length; i++)
        {
            string tok = rest[i];
            if (tok.Equals("--out", StringComparison.OrdinalIgnoreCase) || tok == "-o")
            {
                if (i + 1 >= rest.Length || CliRuntime.IsOptionToken(rest[i + 1]))
                    return CliRuntime.Fail(opts, "Missing output path after --out.", 2);
                outPath = rest[++i];
            }
            else if (tok.StartsWith("--out=", StringComparison.OrdinalIgnoreCase))
            {
                outPath = tok[6..];
                if (string.IsNullOrEmpty(outPath))
                    return CliRuntime.Fail(opts, "Missing output path after --out=.", 2);
            }
            else if (tok.StartsWith("-", StringComparison.Ordinal))
            {
                return CliRuntime.Fail(opts, $"Unknown option '{tok}' for 'setup export-setupvar'. Use positional <out> or --out <out>.", 2);
            }
            else if (outPath == null)
            {
                outPath = tok;
            }
            else
            {
                return CliRuntime.Fail(opts, $"Unexpected argument '{tok}' for 'setup export-setupvar'.", 2);
            }
        }

        var entries = new List<object>();
        var sb = new StringBuilder();
        sb.AppendLine($"# BIOSAnything Runtime Setup Variable Export ({setup.SourceDescription})");

        foreach (var q in setup.AllQuestions)
        {
            if (q.VarRef == null || q.VarRef.IsLegacyCmos) continue;
            ulong defaultVal = (ulong)(q.OptimalDefault ?? 0);
            string? cmd = setup.ExportRuntimeCommand(q, (long)defaultVal) ?? q.VarRef.FormatSetupVarCommand(defaultVal);
            string? ru = q.VarRef.FormatRuEfiHint(defaultVal);
            if (cmd == null) continue;

            entries.Add(new
            {
                q.Id,
                q.QuestionId,
                q.Name,
                q.VarRef.VarStoreName,
                q.VarRef.VarStoreGuid,
                q.VarRef.ByteOffset,
                q.VarRef.BitWidth,
                SetupVarCommand = cmd,
                RuEfiHint = ru,
            });

            sb.AppendLine($"# {q.Name} (QID=0x{q.QuestionId:X4}, Form={q.ParentForm?.Title ?? "-"})");
            sb.AppendLine(cmd);
            if (ru != null) sb.AppendLine($"# {ru}");
        }

        if (!string.IsNullOrEmpty(outPath))
        {
            // QC fix 2026-12-30 (F19): this raw text/JSON writer used to overwrite the input ROM in place with no
            // backup (the last raw writer missed by the F8 output-path guard). Share CheckSafeOutputPath.
            if (CliRuntime.CheckSafeOutputPath(romPath, outPath, opts) is string pathErr)
                return CliRuntime.Fail(opts, pathErr, 2);
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, opts.Json ? System.Text.Json.JsonSerializer.Serialize(entries, CliRuntime.JsonOptions) : sb.ToString());
            if (opts.Json)
                CliRuntime.WriteJson(new { Success = true, Exported = entries.Count, OutputPath = outPath, Format = "json" });
            else
                Console.WriteLine($"Exported {entries.Count} variable command(s) -> {outPath}");
            return 0;
        }

        if (opts.Json)
            CliRuntime.WriteJson(entries);
        else
            Console.Write(sb.ToString());
        return 0;
    }

    private static int RunSetupFlashLocks(ISetupModel setup, CliGlobalOptions opts)
    {
        string[] lockKeywords =
        {
            "BIOS Lock", "FPRR", "Flash Protection Range", "SMI Lock", "SMM Lock",
            "HMRFPO", "Me FW Image Re-Flash", "SPI Lock", "RTC Lock", "FLOCKDN",
        };

        var hits = new List<object>();
        var matched = setup.AllQuestions.Where(q =>
            lockKeywords.Any(kw =>
                q.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                q.Help.Contains(kw, StringComparison.OrdinalIgnoreCase))).ToList();

        foreach (var q in matched)
        {
            // Target unlock value: 0x01 for "Me FW Image Re-Flash" (enable reflash), 0x00 for all lock flags
            ulong unlockVal = q.Name.Contains("Re-Flash", StringComparison.OrdinalIgnoreCase) ? 1UL : 0UL;
            string? setupVarCmd = q.VarRef?.FormatSetupVarCommand(unlockVal);
            string? amiWriterCmd = q.VarRef != null && !q.VarRef.IsLegacyCmos
                ? $"amisetupwriter 0x{q.VarRef.ByteOffset:X} 0x{unlockVal:X}"
                : null;
            string? ruHint = q.VarRef?.FormatRuEfiHint(unlockVal);

            hits.Add(new
            {
                q.Id,
                q.QuestionId,
                q.Name,
                Form = q.ParentForm?.Title,
                q.OptimalDefault,
                UnlockValue = unlockVal,
                VarStore = q.VarRef?.VarStoreName,
                ByteOffset = q.VarRef != null ? $"0x{q.VarRef.ByteOffset:X}" : null,
                SetupVarCommand = setupVarCmd,
                AmiSetupWriterCommand = amiWriterCmd,
                RuEfiHint = ruHint,
            });
        }

        if (opts.Json)
        {
            CliRuntime.WriteJson(new { FlashLockCount = hits.Count, Locks = hits });
            return 0;
        }

        Console.WriteLine($"=== Flash-Lock Auto-Detector (FPT Error 280 / 368 Remediation) ===");
        Console.WriteLine($"Found {matched.Count} flash-lock / write-protect question(s):");
        foreach (var q in matched)
        {
            ulong unlockVal = q.Name.Contains("Re-Flash", StringComparison.OrdinalIgnoreCase) ? 1UL : 0UL;
            Console.WriteLine($"  - {q.Name} (QID=0x{q.QuestionId:X4}, Form={q.ParentForm?.Title ?? "-"}, Default={q.OptimalDefault?.ToString() ?? "?"})");
            if (q.VarRef != null && !q.VarRef.IsLegacyCmos)
            {
                Console.WriteLine($"      {q.VarRef.FormatSetupVarCommand(unlockVal)}");
                Console.WriteLine($"      amisetupwriter 0x{q.VarRef.ByteOffset:X} 0x{unlockVal:X}");
                Console.WriteLine($"      {q.VarRef.FormatRuEfiHint(unlockVal)}");
            }
        }
        return 0;
    }

    private static SetupQuestion? FindQuestion(ISetupModel setup, string selector, IReadOnlyList<SetupQuestion>? pool = null)
    {
        var questions = pool ?? setup.AllQuestions;
        var exactId = questions.FirstOrDefault(q => q.Id.Equals(selector, StringComparison.OrdinalIgnoreCase));
        if (exactId != null) return exactId;

        if (TryParseInt64(selector, out long qid))
        {
            var byQid = questions.FirstOrDefault(q => q.QuestionId == (ushort)qid);
            if (byQid != null) return byQid;
        }

        return questions.FirstOrDefault(q => q.Name.Equals(selector, StringComparison.OrdinalIgnoreCase))
               ?? questions.FirstOrDefault(q => q.Name.Contains(selector, StringComparison.OrdinalIgnoreCase));
    }

    private static (Dictionary<string, string> Params, string[] Positional, string? Error) ExtractParams(string[] args)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pos = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--param", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || CliRuntime.IsOptionToken(args[i + 1]))
                    return (dict, pos.ToArray(), "--param requires key=value.");
                string kv = args[++i];
                int eq = kv.IndexOf('=');
                if (eq > 0) dict[kv[..eq]] = kv[(eq + 1)..];
            }
            else if (args[i].StartsWith("--param=", StringComparison.OrdinalIgnoreCase))
            {
                string kv = args[i][8..];
                int eq = kv.IndexOf('=');
                if (eq > 0) dict[kv[..eq]] = kv[(eq + 1)..];
            }
            else if (CliRuntime.IsOptionToken(args[i]))
            {
                return (dict, pos.ToArray(), $"Unknown option '{args[i]}' for 'recipes'.");
            }
            else
            {
                pos.Add(args[i]);
            }
        }
        return (dict, pos.ToArray(), null);
    }

    private static void ApplyRecipeParameters(IModRecipe recipe, Dictionary<string, string> parameters)
    {
        if (parameters.Count == 0) return;
        var type = recipe.GetType();
        foreach (var (key, val) in parameters)
        {
            var prop = type.GetProperty(key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop != null && prop.CanWrite)
            {
                if (prop.PropertyType == typeof(string)) prop.SetValue(recipe, val);
                else if (prop.PropertyType == typeof(byte[]) && File.Exists(val)) prop.SetValue(recipe, File.ReadAllBytes(val));
                else if (prop.PropertyType == typeof(bool) && bool.TryParse(val, out bool b)) prop.SetValue(recipe, b);
                else if (prop.PropertyType == typeof(int) && int.TryParse(val, out int n)) prop.SetValue(recipe, n);
            }
        }
    }

    private static bool TryParseInt64(string text, out long value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static int UnknownSubcommand(string parent, string action, CliGlobalOptions opts) =>
        CliRuntime.Fail(opts, $"Unknown '{parent}' subcommand: {action}", 1);
}
