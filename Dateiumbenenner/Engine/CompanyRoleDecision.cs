using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Dateiumbenenner.Engine
{
    public interface ICompanyEvidence
    {
        bool IsCompanyCandidate(string? name);
        bool InText(string? name);
        bool HasCompanyEvidence(string? name);
        bool HasCompleteCompanyName(string name);
        IReadOnlyList<DocumentPositionTransfer.Span> Hits(string name);
    }

    public sealed record CompanyRoleDecision(string? Selected, string Reason)
    {
        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex Role = new(@"\b(?:(?<sender>Absender|Rechnungs(?:aus)?steller|Versender|Leistungserbringer)|(?<other>(?:Waren|Rechnungs|Leistungs)?empf(?:ä|ae)nger|(?:Liefer|Versand|Rechnungs)(?:adresse|anschrift)|Lieferung an|Rechnung an|Auftraggeber|Fremdfirma|Hersteller|Subunternehmer|Spedition|Kunde|Bill to|Ship to)|(?<other>An)(?=\s*:))\b", Options);
        private static readonly Regex OnlyDecoration = new(@"^[\s:;|.\-–]*(?:Firma\s*:?[\s]*)?$", Options);
        private static readonly Regex AddressTail = new(@"^[\s,·•|–-]*(?:\d{5}\s+\p{L}|[\p{L} .-]+(?:str(?:aße|asse|\.)|weg|platz)\s*\d)", Options);
        private static readonly char[] Breaks = { '\n', '\r', '\f' };
        private static readonly Regex BusinessName = new(@"\b(?:Stadt(?:verwaltung|kasse)?|Gemeinde(?:verwaltung)?|Landratsamt)\s+\p{Lu}|\b\p{L}*(?:betrieb|service|center|werke)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly Regex NoisyName = new(@"[^\p{L}\p{N}\s&.'()/-]|\b(?:Rechnung|Kunden-Nr|Postfach|IBAN|Telefon)\b|\b(.{4,}?)\s+\1$", Options);

        private enum Zone { Body, Logo, SenderLine, Recipient, Footer }

        private sealed class PageLayout
        {
            private readonly List<int> _starts = new() { 0 };
            private readonly List<int> _pages = new() { 0 };

            internal PageLayout(string text)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c is not ('\r' or '\n' or '\f')) continue;
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    if (c == '\f') _pages.Add(_starts.Count);
                    _starts.Add(i + 1);
                }
            }

            private static int At(List<int> starts, int offset)
            {
                int index = starts.BinarySearch(offset);
                return index >= 0 ? index : ~index - 1;
            }

            internal Zone Locate(int offset)
            {
                int index = At(_starts, offset), page = At(_pages, index);
                int count = (page + 1 < _pages.Count ? _pages[page + 1] : _starts.Count) - _pages[page];
                int line = index - _pages[page] + 1;
                if (count < 8) return line == 1 ? Zone.Logo : Zone.Body;
                // Bei verdichteter OCR zählt die relative Zeilenmitte; bei üblichen 40/60 Zeilen die echte Zeile.
                double position = count < 35 ? (line - 0.5) * 60 / count + 0.5 : line;
                if (position < 5.5) return Zone.Logo;
                if (position is >= 6.5 and < 9.5) return Zone.SenderLine;
                if (position is >= 10.5 and < 18.5) return Zone.Recipient;
                return line > count - Math.Clamp((int)Math.Round(count / 12d), 1, 5) ? Zone.Footer : Zone.Body;
            }
        }

        public static CompanyRoleDecision ForTarget(string text, IEnumerable<string?> names, string target, ICompanyEvidence review)
        {
            var decision = Evaluate(text, names.Append(target), review, forDocument: true, transfer: true);
            return decision.Selected is string winner && SameSpelling(winner, target) ? decision with { Selected = target.Trim() } : decision;
        }

        // Nur typografische Varianten, keine Teilnamen, Übersetzungen oder abweichenden Rechtsformen.
        private static string SpellingKey(string name) => Regex.Replace(Regex.Replace(name.Trim(), @"\.\s*", "."), @"[\s\p{Pd}]+", " ");
        private static bool SameSpelling(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || string.Equals(SpellingKey(a), SpellingKey(b), StringComparison.OrdinalIgnoreCase);

        public bool Selects(string? name) => Selected != null && string.Equals(Selected, name?.Trim(), StringComparison.OrdinalIgnoreCase);

        public static CompanyRoleDecision Evaluate(string text, IEnumerable<string?> names, ICompanyEvidence review, bool forDocument = false, bool transfer = false)
        {
            var possible = new List<string>();
            var explicitSenders = new List<string>();
            var layout = forDocument ? new PageLayout(text) : null;
            var identity = forDocument ? new CompanyIdentityEvidence(text) : null;
            string? best = null;
            int bestScore = int.MinValue;
            var supported = transfer ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) : null;
            foreach (var name in names.OfType<string>().Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                bool civic = identity?.CivicIdentity(name, review) == true;
                if (!(review.HasCompanyEvidence(name) || civic && review.IsCompanyCandidate(name)) || Role.Matches(name).Any(m => name[(m.Index + m.Length)..].TrimStart().StartsWith(':'))) continue;
                int identityWeight = identity?.Weight(name, review, civic) ?? 0;
                bool isolated = false, excluded = false, sender = false, header = false, literal = false, independentHead = false;
                int positionWeight = int.MinValue;
                bool inFooter = false;
                bool transferHit = false;
                foreach (var hit in review.Hits(name))
                {
                    int start = hit.Index == 0 ? 0 : text.LastIndexOfAny(Breaks, hit.Index - 1) + 1;
                    int end = text.IndexOfAny(Breaks, hit.Index + hit.Length);
                    string prefix = text[start..hit.Index], suffix = text[(hit.Index + hit.Length)..(end < 0 ? text.Length : end)];
                    if (forDocument && text.AsSpan(hit.Index, hit.Length).Equals(name, StringComparison.OrdinalIgnoreCase)) literal = true;
                    var zone = layout?.Locate(hit.Index) ?? Zone.Body;
                    bool inHead = zone is Zone.Logo or Zone.SenderLine;
                    bool headerHit = forDocument && (OnlyDecoration.IsMatch(prefix) || OnlyDecoration.IsMatch(suffix) || prefix.TrimEnd().EndsWith(':')
                        || (inHead || hit.Index < 100) && (BusinessName.IsMatch(name) || review.HasCompleteCompanyName(name)))
                        && !Regex.IsMatch(prefix, @"\b(?:durch|bei|mit|von|an|für)\s*$", Options)
                        && !Regex.IsMatch(suffix, @"^\s+(?:ist|hat|wird|war|soll)\b", Options);
                    var role = Role.Matches(prefix).LastOrDefault();
                    bool headingRole = false;
                    if (role == null && OnlyDecoration.IsMatch(prefix))
                    {
                        // A heading can be followed by an empty line or a separate "Firma" line.
                        int before = start;
                        for (int k = 0; before > 0 && k < 4; k++)
                        {
                            int last = before - 1;
                            if (text[last] == '\f') break;
                            if (text[last] == '\n' && last > 0 && text[last - 1] == '\r') last--;
                            before = last == 0 ? 0 : text.LastIndexOfAny(Breaks, last - 1) + 1;
                            string line = text[before..last];
                            if (OnlyDecoration.IsMatch(line)) continue;
                            var heading = Role.Matches(line).LastOrDefault();
                            if (heading != null && OnlyDecoration.IsMatch(line[..heading.Index]) && OnlyDecoration.IsMatch(line[(heading.Index + heading.Length)..]))
                            { role = heading; headingRole = true; }
                            break;
                        }
                    }
                    // Zahlungsempfänger ist nicht das Anschriftenfeld. Nur bei unmittelbar benanntem Zahlungszweck berücksichtigen.
                    if (forDocument && role?.Value.Equals("Empfänger", StringComparison.OrdinalIgnoreCase) == true
                        && Regex.IsMatch(text[Math.Max(0,start-100)..start], @"bei Zahlung angeben\W*$", Options)
                        && Regex.IsMatch(text[(end < 0 ? text.Length : end)..Math.Min(text.Length, (end < 0 ? text.Length : end) + 60)], @"^\s*Verwendungszweck\s*:", Options))
                    { role = null; identityWeight = Math.Max(identityWeight, 75); }
                    bool introducedCompany = forDocument && review.HasCompleteCompanyName(name) && Regex.IsMatch(prefix, @"\bFirma\s*:?\s*$", Options);
                    if ((headerHit || identityWeight > 0 || introducedCompany) && role?.Groups["other"].Success != true)
                    {
                        header = true;
                        if (introducedCompany) identityWeight = Math.Max(identityWeight, 36);
                        if ((inHead || hit.Index < 100) && review.HasCompleteCompanyName(name)) independentHead = true;
                        inFooter |= zone == Zone.Footer;
                        positionWeight = Math.Max(positionWeight, zone switch { Zone.Logo => 28, Zone.SenderLine => 22,
                            Zone.Recipient => -16, Zone.Footer => -6, _ => 0 });
                    }
                    bool other = role?.Groups["other"].Success == true;
                    bool lineEnd = OnlyDecoration.IsMatch(suffix) || AddressTail.IsMatch(suffix);
                    bool labelledSender = role?.Groups["sender"].Success == true && (headingRole || OnlyDecoration.IsMatch(prefix[..role.Index]) && OnlyDecoration.IsMatch(prefix[(role.Index + role.Length)..])) && lineEnd;
                    bool standalone = OnlyDecoration.IsMatch(prefix) && lineEnd;
                    if (other) excluded = true;
                    else if (labelledSender) sender = true;
                    else if (standalone) isolated = true;
                    if (transfer && !other && SameSpelling(text.Substring(hit.Index, hit.Length), name))
                    {
                        // OCR kann zwei Spalten als eine Zeile lesen: „Firma GmbH Firma GmbH“.
                        bool repeatedLine = review.HasCompleteCompanyName(name) && OnlyDecoration.IsMatch(prefix) && SameSpelling(suffix.Trim(), name);
                        transferHit |= labelledSender || standalone || repeatedLine || inHead && headerHit
                            && OnlyDecoration.IsMatch(prefix) && Regex.IsMatch(suffix, @"^\s*[|·•–]");
                    }
                }
                if (sender) explicitSenders.Add(name);
                else if (isolated && !excluded) possible.Add(name);
                if (forDocument && (sender || independentHead || !excluded && (header || isolated || civic)))
                {
                    // Listenreihenfolge entscheidet nur bei Gleichstand. OCR-Doppelungen und angehängte Formularwörter abwerten.
                    int score = identityWeight + (sender ? 200 : 0) + (review.HasCompleteCompanyName(name) ? 70 : 0)
                        + (BusinessName.IsMatch(name) ? 45 : 0) + (isolated ? 10 : 0)
                        + (positionWeight == int.MinValue ? 0 : positionWeight) + (positionWeight > 0 && inFooter ? 8 : 0)
                        + (literal ? 8 : 0) + Math.Min(8, review.Hits(name).Count)
                        - (NoisyName.IsMatch(name) || Regex.IsMatch(name, @"\p{Lu}{3,}\.\s+\p{Lu}") ? 90 : 0);
                    if (score > bestScore) { best = name; bestScore = score; }
                    if (supported != null && transferHit && (!excluded || sender) && identityWeight >= 0
                        && !Regex.IsMatch(name, @"@|://|\bwww\.|\.(?:de|com|net|org|eu|at|ch)$", Options))
                    {
                        var key = SpellingKey(name);
                        if (!supported.TryGetValue(key, out int previous) || score > previous) supported[key] = score;
                    }
                }
            }
            if (transfer)
            {
                if (best != null && supported!.TryGetValue(SpellingKey(best), out int winnerScore)
                    && explicitSenders.Select(SpellingKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() <= 1
                    && supported.All(kv => SameSpelling(kv.Key, best) || winnerScore - kv.Value >= 32)) return new(best, "");
                return new(null, best == null ? "Kein belegter Absender" : "Nur Vorschlag, kein eindeutiger Absendertreffer: " + best);
            }
            if (forDocument) return new(best, "");
            var eligible = explicitSenders.Count > 0 ? explicitSenders : possible;
            return eligible.Count switch
            {
                1 => new(eligible[0], ""),
                0 => new(null, "Kein eindeutiger Absender: nur Adressat, Erwähnung oder kein geeigneter Texttreffer"),
                _ => new(null, "Mehrere plausible Firmen: " + string.Join(", ", eligible))
            };
        }
    }
}