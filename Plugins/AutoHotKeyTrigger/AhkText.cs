namespace AutoHotKeyTrigger
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using GameHelper.Localization;
    using ImGuiNET;

    internal static class AhkText
    {
        internal static PluginLocalization? Current { private get; set; }

        internal static string T(string key, string fallback) =>
            Current?.T(key, fallback) ?? fallback;

        internal static string F(string key, string fallback, params object[] args) =>
            Current?.F(key, fallback, args) ?? string.Format(CultureInfo.CurrentCulture, fallback, args);

        internal static string Label(string key, string fallback, string id) =>
            Current?.Label(key, fallback, id) ?? $"{fallback}##{id}";

        internal static string Title(string key, string fallback, string id) =>
            Current?.Title(key, fallback, id) ?? $"{fallback}###{id}";

        internal static string EnumLabel<TEnum>(TEnum value) where TEnum : struct, Enum
        {
            var raw = value.ToString();
            var keyPrefix = $"enum.{typeof(TEnum).Name}.";
            return raw.Contains(", ")
                ? string.Join("、", raw.Split(", ").Select(part => T(keyPrefix + part, part)))
                : T(keyPrefix + raw, raw);
        }

        internal static bool EnumComboBox<TEnum>(string label, ref TEnum selected) where TEnum : struct, Enum
        {
            var changed = false;
            if (ImGui.BeginCombo(label, EnumLabel(selected)))
            {
                foreach (var value in Enum.GetValues<TEnum>())
                {
                    var isSelected = EqualityComparer<TEnum>.Default.Equals(value, selected);
                    if (ImGui.Selectable(EnumLabel(value), isSelected))
                    {
                        selected = value;
                        changed = true;
                    }

                    if (isSelected) ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            return changed;
        }

        internal static bool LocalizedComboBox(string label, System.Collections.Generic.IEnumerable<string> values, ref string selected, string keyPrefix)
        {
            string Display(string value) => T(keyPrefix + value, value);
            var changed = false;
            if (ImGui.BeginCombo(label, Display(selected)))
            {
                foreach (var value in values)
                {
                    var isSelected = value == selected;
                    if (ImGui.Selectable(Display(value), isSelected))
                    {
                        selected = value;
                        changed = true;
                    }

                    if (isSelected) ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            return changed;
        }

        internal static bool OperatorComboBox(string label, System.Collections.Generic.IEnumerable<string> values, ref string selected)
        {
            string Display(string value) => value switch
            {
                "is" => T("operator.is", "is"),
                "is not" => T("operator.is_not", "is not"),
                "has" => T("operator.has", "has"),
                "not has" => T("operator.not_has", "not has"),
                ">" => T("operator.greater", "greater than"),
                ">=" => T("operator.greater_equal", "greater than or equal to"),
                "<" => T("operator.less", "less than"),
                "<=" => T("operator.less_equal", "less than or equal to"),
                "==" => T("operator.equal", "equal to"),
                _ => value
            };

            var changed = false;
            if (ImGui.BeginCombo(label, Display(selected)))
            {
                foreach (var value in values)
                {
                    var isSelected = value == selected;
                    if (ImGui.Selectable(Display(value), isSelected))
                    {
                        selected = value;
                        changed = true;
                    }

                    if (isSelected) ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            return changed;
        }
    }
}
