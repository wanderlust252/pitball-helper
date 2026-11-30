using System;

namespace SmartRadicalAI;

public static class RadicalNamePatch
{
    public static void PatchTranslation(string term, ref string translation)
    {
        if (string.IsNullOrEmpty(term) || string.IsNullOrEmpty(translation))
        {
            return;
        }

        if (term.StartsWith("Generated/char_", StringComparison.OrdinalIgnoreCase)
            && term.IndexOf("radical", StringComparison.OrdinalIgnoreCase) >= 0
            && term.EndsWith("_name", StringComparison.OrdinalIgnoreCase)
            && translation.IndexOf("Custom", StringComparison.OrdinalIgnoreCase) < 0)
        {
            translation += " Custom";
        }
    }
}
