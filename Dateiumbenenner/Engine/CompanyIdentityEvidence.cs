using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Dateiumbenenner.Engine
{
    public sealed class CompanyIdentityEvidence
    {
        private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex Domain = new(@"(?:@|\bwww\.|https?://(?:www\.)?)(?<brand>[\p{L}\d-]+)\.(?:de|com|net|org|eu|at|ch)\b", Opt);
        private static readonly Regex Office = new(@"^(?<place>[\p{L}-]+(?: [\p{L}-]+){0,2}) (?<office>Stadtverwaltung|Stadtk(?:ä|ae)mmerei|Stadtkasse|Gemeindeverwaltung)$", Opt);
        private static readonly Regex Generic = new(@"^(?:Service|Elektro|Versicherung|AG|GmbH|KG|Containerservice|Schotterwerke|KFZ|Meisterbetrieb|Marktplatz|Zusage|Rechnung|Haus)(?:[\s-]+(?:Service|Elektro|Versicherung|AG|GmbH|KG|Meisterbetrieb|Haus))*$", Opt);
        private static readonly Regex OcrEdge = new(@"^(?:[\p{L}] |[Il|]{2,}\b)|\s[\p{L}]$", RegexOptions.CultureInvariant);
        private static readonly Regex MixedBrand = new(@"^(?<brand>[A-Z][a-z][A-Z][A-Za-z]{0,2})(?:\s|-)" );
        private static readonly Regex CompanyEnding = new(@"\b(?:g?g\.?\s*m\.?\s*b\.?\s*h|mbH|AG|KG(?:aA)?|OHG|SE|GbR|UG(?:\s*\(haftungsbeschr(?:ä|ae)nkt\))?|PartG(?:\s+mbB)?|e\.?\s*(?:K(?:fm|fr)?|H|G|V)\.?)(?![\p{L}\p{N}])(?:\s*(?:&|und)\s*Co\.?\s*(?:KGaA|KG|OHG)\b)?", Opt);
        private readonly HashSet<string> _domains;
        private readonly string _text;

        internal static bool EndsInLegalForm(string name) => CompanyEnding.Matches(name).LastOrDefault() is { } ending
            && ending.Index > 0 && name[(ending.Index + ending.Length)..].Trim(' ','.',',').Length == 0;

        internal CompanyIdentityEvidence(string text)
        {
            _text = text;
            _domains = Domain.Matches(text).Select(m => Key(m.Groups["brand"].Value))
                .Where(k => k.Length >= 4 && k is not ("gmail" or "yahoo" or "outlook" or "hotmail" or "tonline" or "icloud" or "googlemail"))
                .ToHashSet(StringComparer.Ordinal);
        }

        // Nur die Auswahlliste erweitern. Regel 1–4 und die Transferprüfung erhalten die unveränderten Kandidaten.
        public static IEnumerable<string> CompanyChoices(IReadOnlyList<string> candidates)
        {
            var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var original in candidates)
            {
                if (shown.Add(original.Trim())) yield return original;
                var ending = CompanyEnding.Match(original);
                if (!ending.Success) continue;
                var stem = original[..ending.Index].Trim();
                var tail = original[(ending.Index + ending.Length)..].Trim();
                if (!stem.Any(char.IsLetter) || !tail.Any(char.IsLetterOrDigit)
                    || tail.StartsWith('&') || tail.StartsWith("und ", StringComparison.OrdinalIgnoreCase)
                    || (ending.Value.Equals("KG", StringComparison.OrdinalIgnoreCase) && char.IsDigit(stem[^1]))) continue;
                var shortName = original[..(ending.Index + ending.Length)].Trim();
                if (shown.Add(shortName)) yield return candidates.FirstOrDefault(c => c.Trim().Equals(shortName, StringComparison.OrdinalIgnoreCase)) ?? shortName;
            }
        }

        private static string Key(string value) => Regex.Replace(value.ToLowerInvariant().Replace("ä", "ae").Replace("ö", "oe")
            .Replace("ü", "ue").Replace("ß", "ss"), @"[^\p{L}\d]", "");

        internal bool CivicIdentity(string name, ICompanyEvidence review)
        {
            var m = Office.Match(name);
            return m.Success && _domains.Contains(Key(m.Groups["place"].Value)) && review.InText(m.Groups["office"].Value);
        }

        internal int Weight(string name, ICompanyEvidence review, bool civic)
        {
            if (Generic.IsMatch(name)) return -95;
            if (OcrEdge.IsMatch(name) || Regex.IsMatch(name, @"(?:^|\s)(?:Straße|Postfach)\b.*\bFirma\b|^Firma\s+", Opt)) return -85;
            if (civic) return 160;
            if (_domains.Contains(Key(name)))
            {
                // Ein und derselbe Domain-Treffer ist kein zweiter Nachweis des Namens.
                bool separate = review.Hits(name).Any(h =>
                    !Regex.IsMatch(_text[Math.Max(0, h.Index - 12)..h.Index], @"(?:@|www\s*\.|https?://)\s*$", Opt)
                    && !Regex.IsMatch(_text[(h.Index+h.Length)..Math.Min(_text.Length,h.Index+h.Length+8)], @"^[ \t]*\.[ \t]*(de|com|net|org|eu|at|ch)\b", Opt));
                return separate ? 105 : 70;
            }
            if (review.HasCompleteCompanyName(name) && review.Hits(name) is { Count: >= 2 } hits)
            {
                int afterFirst = hits[0].Index + hits[0].Length;
                if (_text.AsSpan(afterFirst, hits[^1].Index - afterFirst).IndexOfAny('\r', '\n', '\f') >= 0) return 45;
            }
            if (Regex.IsMatch(name, @"^[\p{Lu}]{2,}(?:\s*-\s*[\p{Lu}]{2,})+$") && review.Hits(name).Count >= 2) return 60;
            if (MixedBrand.IsMatch(name + " ") && name.All(char.IsLetter) && review.Hits(name).Count >= 2) return 85;
            return 0;
        }

        public static void AddSupportedAbbreviations(List<string> names, string text)
        {
            foreach (var group in names.Select(n => MixedBrand.Match(n)).Where(m => m.Success).GroupBy(m => m.Groups["brand"].Value))
            {
                if (group.Count() < 2 || names.Contains(group.Key, StringComparer.OrdinalIgnoreCase)) continue;
                if (Regex.IsMatch(text, @"(?<![\p{L}\d-])" + Regex.Escape(group.Key) + @"(?![\p{L}\d-])")) names.Add(group.Key);
            }
        }
    }
}