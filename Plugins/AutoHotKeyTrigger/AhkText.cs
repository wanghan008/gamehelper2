namespace AutoHotKeyTrigger
{
    using System.Globalization;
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
