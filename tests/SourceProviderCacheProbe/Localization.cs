namespace Vega.Contracts.Localization;

// Localization does not participate in binary encoding, native state or validation.
// This minimal test-only text helper avoids introducing a Vega binary dependency.
internal static class VegaText
{
    internal static string GetText(string text) => text;
}
