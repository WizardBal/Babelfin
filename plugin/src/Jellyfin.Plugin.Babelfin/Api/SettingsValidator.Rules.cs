using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Babelfin.Configuration;
using Jellyfin.Plugin.Babelfin.Engine.Languages;
using Jellyfin.Plugin.Babelfin.Engine.Selection;
using Jellyfin.Plugin.Babelfin.Settings;

namespace Jellyfin.Plugin.Babelfin.Api;

public static partial class SettingsValidator
{
    private sealed partial class Collector
    {
        public void Layer(SettingsLayer? layer, string path)
        {
            if (layer is null)
            {
                Add(path, "the settings are missing");
                return;
            }

            LanguageList(layer.Understood, Join(path, "understood"));
            LanguageList(layer.Reads, Join(path, "reads"));
            LanguageList(layer.SubtitleLanguages, Join(path, "subtitleLanguages"));

            if (layer.AudioChain is { } chain)
            {
                var chainPath = Join(path, "audioChain");
                Count(chain.Length, MaxAudioSteps, chainPath, "audio steps");
                for (var i = 0; i < chain.Length; i++)
                {
                    var stepPath = $"{chainPath}[{i}]";
                    var step = chain[i];
                    if (step is null)
                    {
                        Add(stepPath, "a step is empty");
                        continue;
                    }

                    Defined(step.Kind, stepPath + ".kind");
                    if (step.Kind == AudioStepKind.Language)
                    {
                        Language(step.Language, stepPath + ".language");
                    }
                    else
                    {
                        Text(step.Language, stepPath + ".language");
                    }

                    Text(step.TitleContains, stepPath + ".titleContains");
                }
            }

            if (layer.TieBreaks is { } ties)
            {
                Count(ties.Length, MaxTieBreaks, Join(path, "tieBreaks"), "tie-breaks");
                for (var i = 0; i < ties.Length; i++)
                {
                    Defined(ties[i], $"{Join(path, "tieBreaks")}[{i}]");
                }
            }

            Defined(layer.ForeignTitles, Join(path, "foreignTitles"));
            Defined(layer.UnlabelledAudio, Join(path, "unlabelledAudio"));
            if (layer.UnlabelledAudio == UnlabelledAudioRule.SpecificLanguage || !string.IsNullOrWhiteSpace(layer.UnlabelledAudioLanguage))
            {
                Language(layer.UnlabelledAudioLanguage, Join(path, "unlabelledAudioLanguage"));
            }

            Defined(layer.OriginalSource, Join(path, "originalSource"));
            Defined(layer.WhenAudioUnderstood, Join(path, "whenAudioUnderstood"));
            Defined(layer.WhenAudioNotUnderstood, Join(path, "whenAudioNotUnderstood"));
            Defined(layer.Sdh, Join(path, "sdh"));
            Defined(layer.Format, Join(path, "format"));
            Defined(layer.Embedded, Join(path, "embedded"));
            Defined(layer.IfNothingMatches, Join(path, "ifNothingMatches"));
            Defined(layer.Memory, Join(path, "memory"));
        }

        public void BurnedInLanguages(IReadOnlyList<string>? values, string path)
        {
            if (values is null || values.Count == 0)
            {
                Add(path, "name at least one burned-in language");
                return;
            }

            LanguageList(values, path);
        }

        private void Rules(List<SmartRule>? rules, string path, bool admin)
        {
            if (rules is null)
            {
                return;
            }

            Count(rules.Count, MaxRules, path, "smart rules");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < rules.Count; i++)
            {
                var rulePath = $"{path}[{i}]";
                var rule = rules[i];
                if (rule is null)
                {
                    Add(rulePath, "a rule is empty");
                    continue;
                }

                Text(rule.Id, rulePath + ".id");
                Text(rule.Name, rulePath + ".name");
                if (!string.IsNullOrWhiteSpace(rule.Id) && !ids.Add(rule.Id.Trim()))
                {
                    Add(rulePath + ".id", $"duplicate rule id '{rule.Id}'");
                }

                Defined(rule.Match, rulePath + ".match");
                Layer(rule.Settings, rulePath + ".settings");

                var conditions = rule.Conditions ?? new List<RuleCondition>();
                Count(conditions.Count, MaxConditionsPerRule, rulePath + ".conditions", "conditions");
                for (var j = 0; j < conditions.Count; j++)
                {
                    Condition(conditions[j], $"{rulePath}.conditions[{j}]", rule.Name, admin);
                }
            }
        }

        private void Condition(RuleCondition? condition, string path, string? ruleName, bool admin)
        {
            if (condition is null)
            {
                Add(path, "a condition is empty");
                return;
            }

            if (!Defined(condition.Kind, path + ".kind"))
            {
                return;
            }

            var values = condition.Values ?? new List<string>();
            Count(values.Count, MaxValuesPerCondition, path + ".values", "values");
            if (condition.Kind != ConditionKind.OriginalLanguageUnderstood && !values.Any(v => !string.IsNullOrWhiteSpace(v)))
            {
                Add(path + ".values", "this condition needs at least one value");
            }

            for (var k = 0; k < values.Count; k++)
            {
                var valuePath = $"{path}.values[{k}]";
                var value = values[k];
                Text(value, valuePath);
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                switch (condition.Kind)
                {
                    case ConditionKind.OriginalLanguage:
                        Language(value, valuePath);
                        break;
                    case ConditionKind.ContentType:
                        var trimmed = value.Trim();
                        if (!string.Equals(trimmed, "movie", StringComparison.OrdinalIgnoreCase) && !string.Equals(trimmed, "episode", StringComparison.OrdinalIgnoreCase))
                        {
                            Add(valuePath, $"content type must be 'movie' or 'episode', not '{value}'");
                        }

                        break;
                    case ConditionKind.TitleMatches when admin && condition.IsRegex:
                        var problem = CheckAdminPattern(value);
                        if (problem is not null)
                        {
                            Add(valuePath, $"smart rule '{ruleName}': the pattern '{value}' {problem}");
                        }

                        break;
                    default:
                        break;
                }
            }
        }

        private void BurnedInFlags(List<BurnedInFlag>? flags, string path, bool allowLibrary)
        {
            if (flags is null)
            {
                return;
            }

            Count(flags.Count, MaxBurnedIn, path, "burned-in flags");
            var seen = new HashSet<(Guid, OverrideScope)>();
            for (var i = 0; i < flags.Count; i++)
            {
                var flagPath = $"{path}[{i}]";
                var flag = flags[i];
                if (flag is null)
                {
                    Add(flagPath, "a flag is empty");
                    continue;
                }

                if (Guid.TryParse(flag.ItemId, out var id) && id != Guid.Empty)
                {
                    if (!seen.Add((id, flag.Scope)))
                    {
                        Add(flagPath + ".itemId", "the same item and scope appear twice");
                    }
                }
                else
                {
                    Add(flagPath + ".itemId", $"'{Clip(flag.ItemId)}' is not an item id");
                }

                if (Defined(flag.Scope, flagPath + ".scope") && flag.Scope == OverrideScope.Library && !allowLibrary)
                {
                    Add(flagPath + ".scope", "a whole-library burned-in flag can only be set by an admin");
                }

                Text(flag.Name, flagPath + ".name");
                Text(flag.SetBy, flagPath + ".setBy");
                BurnedInLanguages(flag.Languages, flagPath + ".languages");
            }
        }

        private void ItemScope(OverrideScope scope, string path, string libraryMessage)
        {
            if (Defined(scope, path) && scope == OverrideScope.Library)
            {
                Add(path, libraryMessage);
            }
        }

        private void LanguageList(IReadOnlyList<string>? values, string path)
        {
            if (values is null)
            {
                return;
            }

            Count(values.Count, MaxLanguagesPerList, path, "languages");
            for (var i = 0; i < values.Count; i++)
            {
                Language(values[i], $"{path}[{i}]");
            }
        }

        private void Language(string? value, string path)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                Add(path, "a language is required");
                return;
            }

            if (!Text(value, path))
            {
                return;
            }

            if (_languages.Resolve(value) is null)
            {
                Add(path, $"unknown language '{value}'");
            }
        }

        private void Words(List<string>? words, string path, int max)
        {
            if (words is null)
            {
                return;
            }

            Count(words.Count, max, path, "entries");
            for (var i = 0; i < words.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(words[i]))
                {
                    Add($"{path}[{i}]", "an entry is empty");
                    continue;
                }

                Text(words[i], $"{path}[{i}]");
            }
        }

        private void Id(string? value, string path, HashSet<Guid> seen, string what)
        {
            if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
            {
                Add(path, $"'{Clip(value)}' is not an item id");
                return;
            }

            if (!seen.Add(id))
            {
                Add(path, $"the same {what} appears twice");
            }
        }

        private bool Text(string? value, string path)
        {
            if (value is not null && value.Length > MaxStringLength)
            {
                Add(path, $"is longer than {MaxStringLength} characters");
                return false;
            }

            return true;
        }

        private void Count(int count, int max, string path, string what)
        {
            if (count > max)
            {
                Add(path, $"at most {max} {what} are allowed ({count} sent)");
            }
        }

        private void Percent(int value, string path)
        {
            if (value is < 0 or > 100)
            {
                Add(path, "must be between 0 and 100");
            }
        }

        private bool Defined<T>(T value, string path)
            where T : struct, Enum
        {
            if (!Enum.IsDefined(value))
            {
                Add(path, $"'{value}' is not a valid choice");
                return false;
            }

            return true;
        }

        private void Defined<T>(T? value, string path)
            where T : struct, Enum
        {
            if (value.HasValue)
            {
                Defined(value.Value, path);
            }
        }

        private static string Clip(string? value) => value is null ? string.Empty : value.Length > 40 ? value[..40] + "…" : value;
    }
}
