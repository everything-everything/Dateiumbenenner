using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Dateiumbenenner.Engine
{
    public enum NumberRuleKind { Maske, Merkmale }

    /// <summary>Lage des Begriffs zur Nummer (bevorzugte Position, kein Muss).</summary>
    public enum KeywordPosition { Beliebig, VorNummer, HinterNummer, Umschlossen }

    /// <summary>
    /// Nummernregel je Firma + Belegart ("*" = alle). Maske: $ = Ziffer, ? = Buchstabe, # = Ziffer oder Buchstabe,
    /// * = beliebiges Zeichen, Leerzeichen = Leerzeichen, sonstige Zeichen w\u00F6rtlich.
    /// Merkmale: ungef\u00E4hre L\u00E4nge und erlaubte Zeichenklassen.
    /// </summary>
    public class NumberRule
    {
        public string Company { get; set; } = "*";
        public string DocType { get; set; } = "*";
        public int Priority { get; set; } = 10;
        public NumberRuleKind Kind { get; set; } = NumberRuleKind.Maske;
        public string? Mask { get; set; }
        public int? MinLength { get; set; }
        public int? MaxLength { get; set; }
        public bool AllowDigits { get; set; } = true;
        public bool AllowLetters { get; set; }
        public bool AllowSpace { get; set; }
        public bool AllowSymbols { get; set; }
        public string? Prefix { get; set; }
        /// <summary>Automatisch aus manueller Auswahl gelernt (niedrige Priorit\u00E4t).</summary>
        public bool Learned { get; set; }
        /// <summary>Gew\u00E4hlte Beispielnummer (daraus wird die Maske \u00FCbersetzt).</summary>
        public string? Example { get; set; }
        /// <summary>Begriff, bei dem die Nummer am wahrscheinlichsten steht (z. B. "Beleg-Nr").</summary>
        public string? Keyword { get; set; }
        public KeywordPosition KeywordPosition { get; set; } = KeywordPosition.Beliebig;
        /// <summary>Zweiter Begriff hinter der Nummer (nur bei "Umschlossen").</summary>
        public string? KeywordEnd { get; set; }
        /// <summary>Ausschlussregel: passende Nummern (beim Begriff, mit Maske/Merkmalen) werden nie als Nummer gew\u00E4hlt.</summary>
        public bool Exclude { get; set; }
        /// <summary>Bisher erkannte Nummern zur Auswahl (nur Dialog).</summary>
        [JsonIgnore] public List<string> Examples { get; set; } = new();

        // Dialog-Sicht auf Keyword/KeywordEnd/KeywordPosition: Begriff vor bzw. nach der Nummer
        private bool _eitherShownAfter;
        private bool _eitherPending;

        /// <summary>Begriff, der vor der Nummer steht (Dialog).</summary>
        [JsonIgnore]
        public string? KeywordBefore
        {
            get => KeywordPosition == KeywordPosition.HinterNummer || (KeywordPosition == KeywordPosition.Beliebig && _eitherShownAfter) ? null : Keyword;
            set => SetKeywords(value, KeywordAfter, KeywordEitherSide);
        }

        /// <summary>Begriff, der hinter der Nummer steht (Dialog).</summary>
        [JsonIgnore]
        public string? KeywordAfter
        {
            get => KeywordPosition switch
            {
                KeywordPosition.HinterNummer => Keyword,
                KeywordPosition.Umschlossen => KeywordEnd,
                KeywordPosition.Beliebig when _eitherShownAfter => Keyword,
                _ => null
            };
            set => SetKeywords(KeywordBefore, value, KeywordEitherSide);
        }

        /// <summary>Ein einzelner Begriff darf vor oder hinter der Nummer stehen (Dialog).</summary>
        [JsonIgnore]
        public bool KeywordEitherSide
        {
            get => string.IsNullOrWhiteSpace(Keyword) ? _eitherPending : KeywordPosition == KeywordPosition.Beliebig;
            set { _eitherPending = value; SetKeywords(KeywordBefore, KeywordAfter, value); }
        }

        private void SetKeywords(string? before, string? after, bool eitherSide)
        {
            bool b = !string.IsNullOrWhiteSpace(before), a = !string.IsNullOrWhiteSpace(after);
            _eitherShownAfter = false;
            if (b && a) { Keyword = before; KeywordEnd = after; KeywordPosition = KeywordPosition.Umschlossen; }
            else if (b) { Keyword = before; KeywordEnd = null; KeywordPosition = eitherSide ? KeywordPosition.Beliebig : KeywordPosition.VorNummer; }
            else if (a) { Keyword = after; KeywordEnd = null; KeywordPosition = eitherSide ? KeywordPosition.Beliebig : KeywordPosition.HinterNummer; _eitherShownAfter = eitherSide; }
            else { Keyword = null; KeywordEnd = null; KeywordPosition = KeywordPosition.Beliebig; }
        }
    }

    public static class NumberRuleStore
    {
        private static List<NumberRule>? _rules;
        private static readonly object Sync = new();
        private const int MaxLearnedPriority = 5;

        public static string FilePath => Path.Combine(Plugins.PluginManager.BaseDirectory, "number_rules.json");

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

        public static List<NumberRule> Rules
        {
            get
            {
                lock (Sync)
                {
                    if (_rules != null) return _rules;
                    try
                    {
                        if (File.Exists(FilePath))
                            _rules = JsonSerializer.Deserialize<List<NumberRule>>(SecureStorage.ReadAllText(FilePath), JsonOptions);
                    }
                    catch { }
                    return _rules ??= new List<NumberRule>();
                }
            }
        }

        public static void Save(IEnumerable<NumberRule> rules)
        {
            var list = rules.Where(r => r != null).ToList();
            lock (Sync)
            {
                _rules = list;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    SecureStorage.WriteAllText(FilePath, JsonSerializer.Serialize(list, JsonOptions));
                }
                catch { }
            }
        }

        private static bool Eq(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
        private static bool IsAny(string? s) => string.IsNullOrWhiteSpace(s) || s.Trim() == "*";

        /// <summary>Quelle von Kandidaten, die durch eine Ausschlussregel entfernt wurden.</summary>
        public const string ExcludedSource = "ausgeschlossen (Regel)";

        /// <summary>Passende Regeln mit Gewichtung nach Genauigkeit (Firma+Belegart 1.0, nur eins 0.8 bzw. 0.7, beides * 0.5) \u2013 ohne Ausschlussregeln.</summary>
        public static List<(NumberRule Rule, double Specificity)> RulesFor(string? company, string? docType) => Matching(company, docType, false);

        /// <summary>Passende Ausschlussregeln.</summary>
        public static List<(NumberRule Rule, double Specificity)> ExcludeRulesFor(string? company, string? docType) => Matching(company, docType, true);

        public static bool HasExcludes(string? company, string? docType) => ExcludeRulesFor(company, docType).Count > 0;

        /// <summary>Werte, die eine Ausschlussregel der Firma + Belegart trifft: Nummern beim Begriff (mit passender Maske/Merkmalen)
        /// bzw. ohne Begriff alle Werte, die genau zur Maske/zu den Merkmalen passen.</summary>
        public static HashSet<string> Excluded(string? company, string? docType, IEnumerable<string?> values, string? text)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rules = ExcludeRulesFor(company, docType);
            if (rules.Count == 0) return result;
            var list = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var (r, _) in rules)
            {
                bool shape = r.Kind == NumberRuleKind.Merkmale || !string.IsNullOrWhiteSpace(r.Mask);
                try
                {
                    if (!string.IsNullOrWhiteSpace(r.Keyword))
                    {
                        if (string.IsNullOrEmpty(text)) continue;
                        foreach (var v in NearKeyword(r, text))
                            if (!shape || Match(r, v) >= 0.999) result.Add(v);
                    }
                    else if (shape)
                        foreach (var v in list)
                            if (Match(r, v) >= 0.999) result.Add(v);
                }
                catch { }
            }
            return result;
        }

        private static List<(NumberRule Rule, double Specificity)> Matching(string? company, string? docType, bool exclude)
        {
            var dt = DocTypeStore.Canonical(docType);
            var result = new List<(NumberRule, double)>();
            foreach (var r in Rules.ToList())
            {
                if (r.Exclude != exclude) continue;
                bool anyC = IsAny(r.Company), anyD = IsAny(r.DocType);
                if (!anyC && !Eq(r.Company, company)) continue;
                if (!anyD && !Eq(DocTypeStore.Canonical(r.DocType), dt)) continue;
                double spec = !anyC && !anyD ? 1.0 : !anyC ? 0.8 : !anyD ? 0.7 : 0.5;
                result.Add((r, spec));
            }
            return result;
        }

        /// <summary>Bewertung eines Wertes (0 = passt zu keiner Regel). H\u00F6chstpriorisierte Regel dominiert.</summary>
        public static double Score(string? company, string? docType, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0;
            double best = 0;
            foreach (var (r, spec) in RulesFor(company, docType))
                best = Math.Max(best, Match(r, value.Trim()) * r.Priority * spec);
            return best;
        }

        /// <summary>\u00C4hnlichkeit 0..1. Exakter Masken-Treffer = 1, Abweichungen (l\u00E4nger/k\u00FCrzer/andere Zeichen) werden abgestuft.</summary>
        public static double Match(NumberRule rule, string value)
        {
            double f;
            if (rule.Kind == NumberRuleKind.Maske)
            {
                if (string.IsNullOrEmpty(rule.Mask)) return 0;
                int dist = Distance(rule.Mask, value);
                if (dist == 0) f = 1.0;
                else
                {
                    double sim = 1.0 - (double)dist / Math.Max(rule.Mask.Length, value.Length);
                    f = sim < 0.5 ? 0 : sim * sim * 0.8;
                }
            }
            else
            {
                int len = value.Length, min = rule.MinLength ?? 0, max = rule.MaxLength ?? int.MaxValue;
                int off = len < min ? min - len : len > max ? len - max : 0;
                double lenF = Math.Max(0, 1.0 - 0.15 * off);
                int bad = value.Count(c => !Allowed(rule, c));
                double clsF = bad == 0 ? 1.0 : Math.Max(0, 0.5 - 0.1 * (bad - 1));
                bool hasDigit = !rule.AllowDigits || value.Any(char.IsDigit);
                f = lenF * clsF * (hasDigit ? 1.0 : 0.5);
            }
            if (!string.IsNullOrEmpty(rule.Prefix) && !value.StartsWith(rule.Prefix, StringComparison.OrdinalIgnoreCase)) f *= 0.7;
            return f;
        }

        private static bool Allowed(NumberRule r, char c) =>
            char.IsDigit(c) ? r.AllowDigits : char.IsLetter(c) ? r.AllowLetters : char.IsWhiteSpace(c) ? r.AllowSpace : r.AllowSymbols;

        private static bool Fits(char m, char c) => m switch
        {
            '$' => char.IsDigit(c),
            '?' => char.IsLetter(c),
            '#' => char.IsLetterOrDigit(c),
            '*' => true,
            ' ' => char.IsWhiteSpace(c),
            _ => char.ToUpperInvariant(m) == char.ToUpperInvariant(c)
        };

        /// <summary>Editierdistanz zwischen Maske und Wert (Ersetzen/Einf\u00FCgen/L\u00F6schen je 1).</summary>
        private static int Distance(string mask, string value)
        {
            var d = new int[mask.Length + 1, value.Length + 1];
            for (int i = 0; i <= mask.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= value.Length; j++) d[0, j] = j;
            for (int i = 1; i <= mask.Length; i++)
                for (int j = 1; j <= value.Length; j++)
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (Fits(mask[i - 1], value[j - 1]) ? 0 : 1));
            return d[mask.Length, value.Length];
        }

        /// <summary>Maske -> Regex (ohne Anker).</summary>
        public static string MaskToRegex(string mask)
        {
            var sb = new StringBuilder();
            foreach (var m in mask)
                sb.Append(m switch
                {
                    '$' => @"\d",
                    '?' => @"\p{L}",
                    '#' => @"[\p{L}\d]",
                    '*' => @"\S",
                    ' ' => @"\s",
                    _ => Regex.Escape(m.ToString())
                });
            return sb.ToString();
        }

        /// <summary>Maske aus einem Beispielwert (Ziffer -> $, Buchstabe -> ?, Rest w\u00F6rtlich).</summary>
        public static string MaskFromValue(string value)
        {
            var sb = new StringBuilder();
            foreach (var c in value.Trim())
                sb.Append(char.IsDigit(c) ? '$' : char.IsLetter(c) ? '?' : char.IsWhiteSpace(c) ? ' ' : c);
            return sb.ToString();
        }

        /// <summary>Nummern-Kandidaten erg\u00E4nzen (Masken-Treffer im Text, Schl\u00FCsselw\u00F6rter der Belegart) und nach Regeln bewerten.</summary>
        public static void Apply(Field number, string? company, string? docType, string? text)
        {
            var rules = RulesFor(company, docType);
            if (!string.IsNullOrEmpty(text))
            {
                foreach (var (r, spec) in rules.Where(x => x.Rule.Kind == NumberRuleKind.Maske && !string.IsNullOrEmpty(x.Rule.Mask))
                             .OrderByDescending(x => x.Rule.Priority * x.Specificity))
                {
                    try
                    {
                        // Vorgegebenes Muster zuerst: exakte Textstellen vor allen anderen Kandidaten
                        foreach (Match m in Regex.Matches(text, @"(?<![\p{L}\d])" + MaskToRegex(r.Mask!) + @"(?![\p{L}\d])", RegexOptions.IgnoreCase))
                            number.Add(m.Value, 100 + r.Priority * spec, "Muster " + r.Mask);
                    }
                    catch { }
                }
                foreach (var (r, spec) in rules.Where(x => !string.IsNullOrWhiteSpace(x.Rule.Keyword)))
                {
                    try
                    {
                        // Bevorzugte Position: zusätzlich zum Muster-Treffer (gleich aufgebaute Nummern an anderer Stelle
                        // bleiben möglich, liegen aber dahinter)
                        var near = NearKeyword(r, text, true).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var v in near)
                        {
                            var existing = number.Candidates.FirstOrDefault(c => c.Value.Equals(v, StringComparison.OrdinalIgnoreCase))?.Score ?? 0;
                            number.Add(v, Math.Max(existing, 50 + r.Priority * spec * Math.Max(0.3, Match(r, v))) + 20, "Begriff " + r.Keyword!.Trim());
                        }
                        // Begriff mit Abstand (weiter hinten in der Zeile, Spalte darunter): schwächer als direkt daneben
                        foreach (var (v, s) in KeywordProximity(r, text))
                        {
                            if (near.Contains(v)) continue;
                            var existing = number.Candidates.FirstOrDefault(c => c.Value.Equals(v, StringComparison.OrdinalIgnoreCase))?.Score ?? 0;
                            number.Add(v, Math.Max(existing, 50 + r.Priority * spec * Math.Max(0.3, Match(r, v))) + 15 * s, "Begriff " + r.Keyword!.Trim());
                        }
                    }
                    catch { }
                }
                var def = DocTypeStore.Get(docType);
                if (def != null)
                    foreach (var kw in def.NumberKeywords.Where(k => !string.IsNullOrWhiteSpace(k)))
                    {
                        try
                        {
                            var rx = new Regex(@"(?<!\p{L})" + Regex.Escape(kw.Trim()) + @"\.?\s*(?:-?\s*(?:Nr\.?|Nummer|No\.?)\s*)?[:#]?\s*([\p{L}\d][\p{L}\d\-/]*)", RegexOptions.IgnoreCase);
                            foreach (Match m in rx.Matches(text))
                                if (DocumentFieldExtractor.ReadValue(text, m.Groups[1].Index) is { } value) number.Add(value, 3, kw.Trim());
                        }
                        catch { }
                    }
            }
            if (rules.Count > 0)
                foreach (var c in number.Candidates.ToList())
                {
                    double bonus = Score(company, docType, c.Value);
                    if (bonus > 0) number.Add(c.Value, c.Score + bonus, c.Source);
                }
            // Gelernte Fundstelle (Begriff davor/dahinter, wievielte gleichartige Nummer, Lage) entscheidet zwischen gleich aufgebauten Nummern
            ValueLocationStore.Apply(number, ValueKind.Nummer, company, docType, text);
            // Ausschlussregeln zuletzt: solche Nummern werden nie gew\u00E4hlt
            var excluded = Excluded(company, docType, number.Candidates.Select(c => c.Value), text);
            if (excluded.Count > 0)
                for (int i = 0; i < number.Candidates.Count; i++)
                    if (excluded.Contains(number.Candidates[i].Value))
                        number.Candidates[i] = number.Candidates[i] with { Score = -1, Source = ExcludedSource };
        }

        private static readonly Regex NumberWordRx = new(@"^(?<stem>.*?\p{L})[\s\-.]*(?:nummer|number|nr|no)\.?$", RegexOptions.IgnoreCase);

        /// <summary>Begriff als Regex. <paramref name="loose"/>: „…nummer“, „…-Nr.“, „… Nr“ und „… No.“ gelten als gleich
        /// (Fugen-s optional), Leerzeichen/Bindestriche/Punkte im Begriff sind beliebig.</summary>
        private static string KeywordRegex(string keyword, bool loose)
        {
            var k = keyword.Trim();
            if (!loose) return Regex.Escape(k);
            k = k.TrimEnd(':', '#').Trim();
            static string Flex(string s) => string.Join(@"[\s\-.]*", Regex.Split(s, @"[\s\-.]+").Where(p => p.Length > 0).Select(Regex.Escape));
            var m = NumberWordRx.Match(k);
            if (!m.Success) return Flex(k);
            var stem = m.Groups["stem"].Value;
            var core = stem.Length > 3 && stem.EndsWith("s", StringComparison.OrdinalIgnoreCase) ? Flex(stem[..^1]) + "s?" : Flex(stem);
            return core + @"[\s\-.]*(?:nummer|number|nr|no)(?!\p{L})";
        }

        private static List<int> LineStarts(string text)
        {
            var starts = new List<int> { 0 };
            for (int i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
            return starts;
        }

        private static int LineOf(List<int> starts, int index)
        {
            int l = starts.BinarySearch(index);
            return l < 0 ? ~l - 1 : l;
        }

        /// <summary>Werte zum Begriff einer Masken-Regel mit Abstand: weiter entfernt in derselben Zeile (andere Wörter dazwischen)
        /// oder bis zu 3 Zeilen darunter in derselben Spalte (Tabellenkopf). Stärke 0..1 je Wert.</summary>
        private static Dictionary<string, double> KeywordProximity(NumberRule r, string text)
        {
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(r.Keyword) || r.Kind != NumberRuleKind.Maske || string.IsNullOrEmpty(r.Mask) || string.IsNullOrEmpty(text)) return result;
            var values = Regex.Matches(text, @"(?<![\p{L}\d])" + MaskToRegex(r.Mask) + @"(?![\p{L}\d])", RegexOptions.IgnoreCase)
                .Where(m => m.Value.Any(char.IsDigit)).ToList();
            if (values.Count == 0) return result;
            var keys = Regex.Matches(text, @"(?<!\p{L})(?:" + KeywordRegex(r.Keyword, true) + @")(?!\p{L})", RegexOptions.IgnoreCase);
            if (keys.Count == 0) return result;
            var starts = LineStarts(text);
            bool before = r.KeywordPosition != KeywordPosition.HinterNummer;
            bool after = r.KeywordPosition is KeywordPosition.Beliebig or KeywordPosition.HinterNummer;
            foreach (Match k in keys)
            {
                int kl = LineOf(starts, k.Index), kc = k.Index - starts[kl], ke = kc + k.Length;
                foreach (var v in values)
                {
                    int vl = LineOf(starts, v.Index), vc = v.Index - starts[vl], ve = vc + v.Length;
                    double s = 0;
                    if (vl == kl)
                    {
                        bool right = v.Index >= k.Index + k.Length;
                        if (right ? !before : !after || v.Index + v.Length > k.Index) continue;
                        int from = right ? k.Index + k.Length : v.Index + v.Length, to = right ? v.Index : k.Index;
                        int words = Regex.Matches(text.Substring(from, to - from), @"\p{L}{2,}").Count;
                        int between = values.Count(o => o.Index >= from && o.Index + o.Length <= to);
                        s = 0.9 - 0.1 * Math.Min(words, 4) - 0.3 * between;
                    }
                    else if (before && vl > kl && vl - kl <= 3 && vc < ke + 3 && ve > kc - 3)
                    {
                        // Spalte unter dem Begriff; ein gleich aufgebauter Wert dazwischen ist näher dran,
                        // ein eigener Begriff direkt davor („Auftrag 9876-54“) gehört zu diesem Wert
                        int between = values.Count(o => o != v && LineOf(starts, o.Index) is int ol && ol > kl && ol < vl
                                                        && o.Index - starts[ol] < ke + 3 && o.Index - starts[ol] + o.Length > kc - 3);
                        bool ownLabel = Regex.IsMatch(text.Substring(starts[vl], vc), @"\p{L}{2,}\.?[:#]?[^\S\n]{0,2}$");
                        s = 0.85 - 0.1 * (vl - kl - 1) - 0.3 * between - (ownLabel ? 0.4 : 0);
                    }
                    if (s <= 0.1) continue;
                    var key = v.Value.Trim();
                    if (!result.TryGetValue(key, out var cur) || cur < s) result[key] = s;
                }
            }
            return result;
        }

        /// <summary>Werte an der bevorzugten Begriffsposition (gleiche Zeile oder Folgezeile).
        /// <paramref name="loose"/>: Schreibvarianten des Begriffs („Belegnummer“ = „Beleg-Nr.“) zulassen.</summary>
        private static IEnumerable<string> NearKeyword(NumberRule r, string text, bool loose = false)
        {
            if (r.Kind != NumberRuleKind.Maske || string.IsNullOrEmpty(r.Mask))
            {
                foreach (var value in NearUnmaskedKeyword(r, text, loose)) yield return value;
                yield break;
            }
            string Kw(string k) => @"(?<!\p{L})(?:" + KeywordRegex(k, loose) + @")(?!\p{L})\.?\s*[:#]?";
            string val = @"(?<![\p{L}\d])(?<v>" + MaskToRegex(r.Mask) + @")(?![\p{L}\d])";
            const string gap = @"[^\S\n]*(?:\n[^\S\n]*)?";
            var patterns = new List<string>();
            if (r.KeywordPosition is KeywordPosition.Beliebig or KeywordPosition.VorNummer)
                patterns.Add(Kw(r.Keyword!) + gap + val);
            if (r.KeywordPosition is KeywordPosition.Beliebig or KeywordPosition.HinterNummer)
                patterns.Add(val + gap + @"(?<!\p{L})(?:" + KeywordRegex(r.Keyword!, loose) + @")(?!\p{L})");
            if (r.KeywordPosition == KeywordPosition.Umschlossen)
                patterns.Add(Kw(r.Keyword!) + gap + val + gap + (string.IsNullOrWhiteSpace(r.KeywordEnd) ? "" : @"(?<!\p{L})(?:" + KeywordRegex(r.KeywordEnd, loose) + @")(?!\p{L})"));
            foreach (var p in patterns)
                foreach (Match m in Regex.Matches(text, p, RegexOptions.IgnoreCase))
                {
                    var v = m.Groups["v"].Value.Trim();
                    if (v.Any(char.IsDigit)) yield return v;
                }
        }

        private static IEnumerable<string> NearUnmaskedKeyword(NumberRule r, string text, bool loose)
        {
            string Key(string keyword) => @"(?<!\p{L})(?:" + KeywordRegex(keyword, loose) + @")(?!\p{L})";
            foreach (Match key in Regex.Matches(text, Key(r.Keyword!), RegexOptions.IgnoreCase))
            {
                if (r.KeywordPosition != KeywordPosition.HinterNummer)
                {
                    var tail = text[(key.Index + key.Length)..];
                    var lead = Regex.Match(tail, @"^[^\S\r\n]*\.?[:#]?[^\S\r\n]*(?:\r?\n[^\S\r\n]*)?");
                    tail = tail[lead.Length..];
                    bool enclosed = r.KeywordPosition == KeywordPosition.Umschlossen && !string.IsNullOrWhiteSpace(r.KeywordEnd);
                    if (enclosed)
                    {
                        var close = Regex.Match(tail, Key(r.KeywordEnd!), RegexOptions.IgnoreCase);
                        if (!close.Success) continue;
                        tail = tail[..close.Index].TrimEnd();
                    }
                    var value = DocumentFieldExtractor.ReadValue(tail, 0);
                    if (value != null && (!enclosed || value.Length == tail.Length)) yield return value;
                }
                if (r.KeywordPosition is KeywordPosition.Beliebig or KeywordPosition.HinterNummer)
                {
                    var before = text[..key.Index];
                    int lineStart = before.LastIndexOf('\n');
                    if (lineStart > 0 && string.IsNullOrWhiteSpace(before[(lineStart + 1)..]))
                        lineStart = before.LastIndexOf('\n', lineStart - 1);
                    var line = before[(lineStart + 1)..].TrimEnd();
                    foreach (Match token in Regex.Matches(line, @"(?<![\p{L}\d_.,/|+\-])[\p{L}\d]"))
                    {
                        var value = DocumentFieldExtractor.ReadValue(line, token.Index);
                        if (value == null || token.Index + value.Length != line.Length) continue;
                        yield return value;
                        break;
                    }
                }
            }
        }

        /// <summary>Bester Wert aus Kandidaten und Text nach Regeln (null, wenn keine Regel passt).</summary>
        public static string? Best(string? company, string? docType, IEnumerable<string?> candidates, string? text)
        {
            if (RulesFor(company, docType).Count == 0 && !ValueLocationStore.Has(ValueKind.Nummer, company, docType)) return null;
            var f = new Field();
            int n = 0;
            foreach (var c in candidates) f.Add(c, Math.Max(0, 1 - 0.01 * n++), "Kandidat");
            Apply(f, company, docType, text);
            var list = f.Candidates.Select(c => (c.Value, S: Score(company, docType, c.Value), T: c.Score, L: c.Source == "Fundstelle" || c.Source.StartsWith("Begriff ", StringComparison.Ordinal)))
                .Where(x => x.T >= 0 && (x.S > 0 || x.L)).ToList();
            // Von Hand vorgegebenes Muster hat Vorrang vor einer gelernten Fundstelle anders aufgebauter Nummern
            // (z. B. Muster „$$$$$ ?“ → „12345 B“, nicht die Kundennummer „12345“ darüber)
            var manual = RulesFor(company, docType).Where(x => !x.Rule.Learned && x.Rule.Kind == NumberRuleKind.Maske && !string.IsNullOrEmpty(x.Rule.Mask)).ToList();
            if (manual.Count > 0)
            {
                var spec = manual.Max(x => x.Specificity);
                var top = manual.Where(m => m.Specificity == spec).ToList();
                var fit = list.Where(x => top.Any(m => Match(m.Rule, x.Value) >= 0.999)).ToList();
                // Muster ist Pflicht: ohne genauen Treffer nur OCR-Lesefehler (O/0, I/1, Leerzeichen …) zulassen – eine anders
                // aufgebaute Nummer (z. B. Durchwahl „06206-9884-827“ zu „$$$$$$$$$$$$“) nie; dann entscheidet der Begriff (null)
                if (fit.Count == 0)
                {
                    fit = list.Where(x => top.Any(m => OcrFits(m.Rule, x.Value))).ToList();
                    // Kern der Nummer ohne Zusatz (z. B. „23063123“ zu „$$$$$$$$? / $“, wenn im Text nur „23063123 / …“ steht)
                    if (fit.Count == 0) fit = list.Where(x => top.Any(m => PrefixFits(m.Rule, x.Value))).ToList();
                    if (fit.Count == 0) return null;
                }
                if (fit.Count > 0)
                {
                    list = fit;
                    // Muster + Begriff vor Position: steht eine passende Nummer beim Begriff der Regel (auch mit Abstand),
                    // entscheiden Vorkommen/Lage bzw. die Reihenfolge der Kandidaten nur noch zwischen diesen
                    if (!string.IsNullOrEmpty(text))
                    {
                        var byTerm = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        void Put(string v, double s) { if (!byTerm.TryGetValue(v, out var c) || c < s) byTerm[v] = s; }
                        foreach (var (m, _) in top.Where(m => !string.IsNullOrWhiteSpace(m.Rule.Keyword)))
                        {
                            try
                            {
                                foreach (var v in NearKeyword(m, text, true).Where(v => Match(m, v) >= 0.999)) Put(v, 1.0);
                                foreach (var (v, s) in KeywordProximity(m, text)) Put(v, s);
                            }
                            catch { }
                        }
                        var near = fit.Where(x => byTerm.ContainsKey(x.Value)).ToList();
                        if (near.Count > 0)
                        {
                            // Nur die am nächsten beim Begriff stehenden Werte bleiben
                            var max = near.Max(x => byTerm[x.Value]);
                            list = near.Where(x => byTerm[x.Value] >= max - 0.1).ToList();
                        }
                    }
                }
            }
            // Wert direkt hinter Telefon/Durchwahl/Fax/IBAN/USt … ist keine Belegnummer, solange es andere gibt
            // (nur „links daneben“: ein Spaltenkopf darüber kann in Tabellen zu einer anderen Spalte gehören)
            if (list.Count > 1 && !string.IsNullOrEmpty(text))
            {
                var own = list.Where(x => !ForeignLabel(text, x.Value)).ToList();
                if (own.Count > 0) list = own;
            }
            return list.OrderByDescending(x => x.T).ThenByDescending(x => x.S).FirstOrDefault().Value;
        }

        private static readonly Regex ForeignLabelRx = new(
            @"durchwahl|telefon|telefax|\btel\b|\bfon\b|\bfax\b|mobil|handy|\biban\b|\bbic\b|\bblz\b|\bkonto|bankverbindung|\bust\b|ust-?id|umsatzsteuer|steuer|\bst\.?-?nr|\bhr[ab]\b|amtsgericht|registergericht|\bplz\b|postfach|e-?mail|\bwww\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Steht direkt links neben dem Wert ein Begriff, der zu keiner Belegnummer gehört (Telefon, Durchwahl, Fax, IBAN, USt …)?</summary>
        private static bool ForeignLabel(string text, string value)
        {
            try
            {
                var hit = ValueSources.Locate(SourceField.Nummer, text, value);
                return hit?.Label != null && hit.Where == "links daneben" && ForeignLabelRx.IsMatch(hit.Label);
            }
            catch { return false; }
        }

        /// <summary>Passt der Wert zur Maske, wenn man typische OCR-Lesefehler zulässt (O/D↔0, I/l/|↔1, S↔5, B↔8, Z↔2, G↔6,
        /// Leerzeichen in der Nummer)? Höchstens zwei Verwechslungen, Trennzeichen müssen stimmen.</summary>
        private static bool OcrFits(NumberRule rule, string value)
        {
            if (rule.Kind != NumberRuleKind.Maske || string.IsNullOrEmpty(rule.Mask)) return false;
            var mask = rule.Mask.Trim();
            var v = mask.Contains(' ') ? value.Trim() : new string(value.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (v.Length != mask.Length) return false;
            int swaps = 0;
            for (int i = 0; i < v.Length; i++)
            {
                if (Fits(mask[i], v[i])) continue;
                bool ocr = mask[i] switch
                {
                    '$' => "ODoQIl|SBZG".IndexOf(v[i]) >= 0,
                    '?' => "015826".IndexOf(v[i]) >= 0,
                    _ => false
                };
                if (!ocr || ++swaps > 2) return false;
            }
            return true;
        }

        /// <summary>Passt der Wert genau auf den vorderen Teil der Maske bis zu einem Wechsel der Zeichenart
        /// (z. B. „23063123“ auf „$$$$$$$$“ von „$$$$$$$$? / $“) und deckt den Großteil der Platzhalter ab?</summary>
        private static bool PrefixFits(NumberRule rule, string value)
        {
            if (rule.Kind != NumberRuleKind.Maske || string.IsNullOrEmpty(rule.Mask)) return false;
            var mask = rule.Mask.Trim();
            var v = value.Trim();
            if (v.Length < 4 || v.Length >= mask.Length) return false;
            for (int i = 0; i < v.Length; i++)
                if (!Fits(mask[i], v[i])) return false;
            if (mask[v.Length] == mask[v.Length - 1]) return false;
            static bool Slot(char c) => c is '$' or '?' or '#';
            int slots = mask.Count(Slot);
            return slots > 0 && v.Length >= 0.6 * slots;
        }

        /// <summary>Mehrere Masken in einem Feld, getrennt durch „;“ (ein „/“ kann Teil der Nummer sein).</summary>
        public static List<string> SplitMasks(string? masks) =>
            (masks ?? "").Split(';').Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).ToList();

        /// <summary>Manuelle Masken-Regeln setzen/entfernen (z. B. aus dem INI-Plugin). Mehrere Masken mit „;“ – die erste hat Vorrang.
        /// Ausschlussregeln bleiben unverändert.</summary>
        public static void SetManualMask(string? company, string? docType, string? mask) => SetManualMask(company, docType, mask, null, null);

        /// <summary>Wie oben; mit Belegtext wird bei Regeln ohne Begriff der Begriff an der Fundstelle der Nummer eingetragen
        /// (z. B. „Rechnung-Nr.“ links daneben → Begriff vor Nummer).</summary>
        public static void SetManualMask(string? company, string? docType, string? mask, string? text, string? value)
        {
            if (string.IsNullOrWhiteSpace(company) || string.IsNullOrWhiteSpace(docType)) return;
            var masks = SplitMasks(mask);
            var dt = DocTypeStore.Canonical(docType);
            var list = Rules.ToList();
            // Regeln nur mit Begriff (ohne Maske) bleiben unverändert
            bool Own(NumberRule r) => !r.Learned && !r.Exclude && r.Kind == NumberRuleKind.Maske
                                      && (!string.IsNullOrWhiteSpace(r.Mask) || string.IsNullOrWhiteSpace(r.Keyword))
                                      && Eq(r.Company, company) && Eq(DocTypeStore.Canonical(r.DocType), dt);
            list.RemoveAll(r => Own(r) && !masks.Contains(r.Mask?.Trim() ?? "", StringComparer.Ordinal));
            for (int i = 0; i < masks.Count; i++)
            {
                int priority = Math.Max(MaxLearnedPriority + 1, 10 - i);
                var own = list.Where(x => Own(x) && string.Equals(x.Mask?.Trim(), masks[i], StringComparison.Ordinal)).ToList();
                if (own.Count == 0)
                {
                    var r = new NumberRule { Company = company.Trim(), DocType = dt ?? docType.Trim(), Mask = masks[i] };
                    list.Add(r);
                    own.Add(r);
                }
                foreach (var r in own)
                {
                    r.Priority = priority;
                    if (string.IsNullOrWhiteSpace(r.Keyword) && TermFromText(masks[i], text, value) is { } term)
                    {
                        r.Keyword = term.Keyword;
                        r.KeywordEnd = null;
                        r.KeywordPosition = term.Position;
                        if (r.Example == null && Match(r, term.Value) >= 0.999) r.Example = term.Value;
                    }
                }
            }
            Save(list);
        }

        /// <summary>Bestehende Masken-Regeln der Firma + Belegart ohne Begriff: Begriff an der Fundstelle im Belegtext nachtragen.</summary>
        public static bool FillMaskKeywords(string? company, string? docType, string? text, string? value)
        {
            if (string.IsNullOrWhiteSpace(company) || string.IsNullOrWhiteSpace(docType) || string.IsNullOrEmpty(text)) return false;
            var dt = DocTypeStore.Canonical(docType);
            var list = Rules.ToList();
            bool changed = false;
            foreach (var r in list.Where(r => !r.Learned && !r.Exclude && r.Kind == NumberRuleKind.Maske && !string.IsNullOrWhiteSpace(r.Mask)
                                              && string.IsNullOrWhiteSpace(r.Keyword) && Eq(r.Company, company) && Eq(DocTypeStore.Canonical(r.DocType), dt)))
            {
                if (TermFromText(r.Mask, text, value) is not { } term) continue;
                r.Keyword = term.Keyword;
                r.KeywordEnd = null;
                r.KeywordPosition = term.Position;
                if (r.Example == null && Match(r, term.Value) >= 0.999) r.Example = term.Value;
                changed = true;
            }
            if (changed) Save(list);
            return changed;
        }

        /// <summary>Begriff an der Fundstelle der Nummer zur Maske: bevorzugt <paramref name="value"/>, sonst die erste passende Nummer im Text.
        /// Nur Begriffe mit Nummern-Thema
        public static (string Keyword, KeywordPosition Position, string Value)? TermFromText(string? mask, string? text, string? value = null)
        {
            if (string.IsNullOrWhiteSpace(mask) || string.IsNullOrEmpty(text)) return null;
            try
            {
                var rx = MaskToRegex(mask.Trim());
                var values = new List<string>();
                if (!string.IsNullOrWhiteSpace(value) && Regex.IsMatch(value.Trim(), "^" + rx + "$", RegexOptions.IgnoreCase)) values.Add(value.Trim());
                values.AddRange(Regex.Matches(text, @"(?<![\p{L}\d])" + rx + @"(?![\p{L}\d])", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
                    .Select(m => m.Value.Trim()).Where(v => v.Any(char.IsDigit)).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
                // Zuletzt die Fundstelle der erkannten Nummer selbst, auch wenn sie (noch) nicht zur Maske passt
                if (!string.IsNullOrWhiteSpace(value) && !values.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase)) values.Add(value.Trim());
                foreach (var v in values)
                {
                    var hit = ValueSources.Locate(SourceField.Nummer, text, v);
                    if (hit?.Label == null || !ValueSources.IsTopicOf(SourceField.Nummer, hit.Topic)) continue;
                    var kw = hit.Label.Trim().TrimEnd(':', '#').Trim();
                    if (kw.Length == 0 || !kw.Any(char.IsLetter)) continue;
                    return (kw, hit.Where == "rechts daneben" ? KeywordPosition.HinterNummer : KeywordPosition.VorNummer, v);
                }
            }
            catch { }
            return null;
        }

        /// <summary>Aus manueller Auswahl lernen: gelernte Regel anlegen bzw. verst\u00E4rken (max. Priorit\u00E4t 5).</summary>
        public static void Learn(string? company, string? docType, string? value)
        {
            if (string.IsNullOrWhiteSpace(company) || string.IsNullOrWhiteSpace(docType) || string.IsNullOrWhiteSpace(value)) return;
            var mask = MaskFromValue(value);
            var list = Rules.ToList();
            var r = list.FirstOrDefault(x => x.Learned && Eq(x.Company, company) && Eq(x.DocType, DocTypeStore.Canonical(docType)) && x.Mask == mask);
            if (r != null) r.Priority = Math.Min(MaxLearnedPriority, r.Priority + 1);
            else list.Add(new NumberRule { Company = company.Trim(), DocType = DocTypeStore.Canonical(docType) ?? docType.Trim(), Mask = mask, Priority = 1, Learned = true });
            Save(list);
        }
    }

    /// <summary>In welches Feld die Nummer eingetragen wird. Automatisch = nach Belegart (Rechnung \u2192 Rechnungsnummer, sonst Belegnummer).</summary>
    public enum NumberTarget { Automatisch, Rechnungsnummer, Belegnummer, Keine }

    public class NumberTargetRule
    {
        public string Company { get; set; } = "*";
        public string DocType { get; set; } = "*";
        public NumberTarget Target { get; set; }
    }

    /// <summary>Nummernfeld je Firma + Belegart ("*" = alle), z. B. Lieferschein von Firma X: Belegnummer bzw. keine Nummer.</summary>
    public static class NumberTargetStore
    {
        private static List<NumberTargetRule>? _rules;
        private static readonly object Sync = new();
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

        public static string FilePath => Path.Combine(Plugins.PluginManager.BaseDirectory, "number_targets.json");

        public static List<NumberTargetRule> Rules
        {
            get
            {
                lock (Sync)
                {
                    if (_rules != null) return _rules;
                    try
                    {
                        if (File.Exists(FilePath))
                            _rules = JsonSerializer.Deserialize<List<NumberTargetRule>>(SecureStorage.ReadAllText(FilePath), JsonOptions);
                    }
                    catch { }
                    return _rules ??= new List<NumberTargetRule>();
                }
            }
        }

        public static void Save(IEnumerable<NumberTargetRule> rules)
        {
            var list = rules.Where(r => r != null && r.Target != NumberTarget.Automatisch).ToList();
            lock (Sync)
            {
                _rules = list;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    SecureStorage.WriteAllText(FilePath, JsonSerializer.Serialize(list, JsonOptions));
                }
                catch { }
            }
        }

        private static bool IsAny(string? s) => string.IsNullOrWhiteSpace(s) || s.Trim() == "*";

        /// <summary>Eingestelltes Nummernfeld (genaueste Regel gewinnt), sonst Automatisch.</summary>
        public static NumberTarget Get(string? company, string? docType)
        {
            var rules = Rules;
            if (rules.Count == 0) return NumberTarget.Automatisch;
            var dt = DocTypeStore.Canonical(docType);
            NumberTarget best = NumberTarget.Automatisch;
            int bestSpec = -1;
            foreach (var r in rules)
            {
                bool anyC = IsAny(r.Company), anyD = IsAny(r.DocType);
                if (!anyC && !string.Equals(r.Company.Trim(), company?.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                if (!anyD && !string.Equals(DocTypeStore.Canonical(r.DocType), dt, StringComparison.OrdinalIgnoreCase)) continue;
                int spec = (anyC ? 0 : 2) + (anyD ? 0 : 1);
                if (spec > bestSpec) { bestSpec = spec; best = r.Target; }
            }
            return best;
        }

        /// <summary>Nummernfeld f\u00FCr genau diese Firma + Belegart setzen (Automatisch = Eintrag entfernen).</summary>
        public static void Set(string? company, string? docType, NumberTarget target)
        {
            if (string.IsNullOrWhiteSpace(company) || string.IsNullOrWhiteSpace(docType)) return;
            var dt = DocTypeStore.Canonical(docType) ?? docType.Trim();
            var list = Rules.Where(r => !(string.Equals(r.Company.Trim(), company.Trim(), StringComparison.OrdinalIgnoreCase)
                                          && string.Equals(DocTypeStore.Canonical(r.DocType), dt, StringComparison.OrdinalIgnoreCase))).ToList();
            if (target != NumberTarget.Automatisch) list.Add(new NumberTargetRule { Company = company.Trim(), DocType = dt, Target = target });
            Save(list);
        }
    }

    /// <summary>Belegart mit Umschreibungen (z. B. "Sendeinformation" -> Lieferschein) und Schl\u00FCsselw\u00F6rtern f\u00FCr die Nummer.</summary>
    public class DocTypeDefinition
    {
        public string Name { get; set; } = "";
        public List<string> Synonyms { get; set; } = new();
        public List<string> NumberKeywords { get; set; } = new();
    }

    public static class DocTypeStore
    {
        private static List<DocTypeDefinition>? _items;
        private static readonly object Sync = new();

        public static string FilePath => Path.Combine(Plugins.PluginManager.BaseDirectory, "doc_types.json");

        private static List<DocTypeDefinition> Defaults() => new()
        {
            new() { Name = "Rechnung", NumberKeywords = { "Rechnungsnummer", "Rechnungsnr", "Rechnung" } },
            new() { Name = "Sammelrechnung", NumberKeywords = { "Rechnungsnummer", "Rechnungsnr" } },
            new() { Name = "Stornorechnung", NumberKeywords = { "Stornorechnung", "Rechnungsnummer" } },
            new() { Name = "Gutschrift", NumberKeywords = { "Gutschriftsnummer", "Gutschriftsnr", "Gutschrift" } },
            new() { Name = "Barverkauf", NumberKeywords = { "Barverkauf", "Rechnungsnummer" } },
            new() { Name = "Beleg", NumberKeywords = { "Belegnummer", "Belegnr", "Beleg" } },
            new() { Name = "Angebot", NumberKeywords = { "Angebotsnummer", "Angebotsnr", "Angebot" } },
            new() { Name = "Lieferschein", Synonyms = { "Sendeinformation", "Versandmitteilung", "Lieferavis" }, NumberKeywords = { "Lieferscheinnummer", "Lieferschein", "Liefernr", "Sendungsnummer" } },
            new() { Name = "Bestellung", NumberKeywords = { "Bestellnummer", "Bestellung" } },
            new() { Name = "Mahnung", NumberKeywords = { "Mahnungsnummer", "Mahnung" } },
            new() { Name = "Rechnungskorrektur", Synonyms = { "Korrekturrechnung" }, NumberKeywords = { "Rechnungsnummer", "Korrekturnummer", "Rechnungskorrektur" } },
            new() { Name = "Korrektur", NumberKeywords = { "Korrekturnummer", "Korrektur" } },
            new() { Name = "Reparaturrechnung", NumberKeywords = { "Rechnungsnummer", "Rechnungsnr", "Reparaturrechnung" } },
            new() { Name = "Gutschriftsrechnung", NumberKeywords = { "Gutschriftsnummer", "Rechnungsnummer", "Gutschriftsrechnung" } },
            new() { Name = "Storno", NumberKeywords = { "Stornonummer", "Storno" } },
            new() { Name = "Avis", NumberKeywords = { "Avisnummer", "Avis" } },
            new() { Name = "Lastschrift-Avis", NumberKeywords = { "Avisnummer", "Lastschrift-Avis", "Avis" } },
            new() { Name = "Sendungsinformation", Synonyms = { "Sendunginformation" }, NumberKeywords = { "Sendungsnummer", "Lieferscheinnummer", "Sendungsinformation" } },
            new() { Name = "Werkstattauftrag", Synonyms = { "Werkstatt-Auftrag", "Werkstatt Auftrag" }, NumberKeywords = { "Auftragsnummer", "Auftragsnr", "Werkstattauftrag" } },
            new() { Name = "Reparaturauftrag", NumberKeywords = { "Auftragsnummer", "Auftragsnr", "Reparaturauftrag" } },
            new() { Name = "Materialschein", NumberKeywords = { "Materialscheinnummer", "Materialschein" } },
            new() { Name = "Auftrag", NumberKeywords = { "Auftragsnummer", "Auftragsnr", "Auftrag" } },
            new() { Name = "Auftragsbestätigung", NumberKeywords = { "Auftragsnummer", "Auftragsnr", "Auftragsbestätigung" } },
            new() { Name = "Schreiben", NumberKeywords = { "Aktenzeichen", "Zeichen", "Schreiben" } },
        };

        public static List<DocTypeDefinition> Items
        {
            get
            {
                lock (Sync)
                {
                    if (_items != null) return _items;
                    try
                    {
                        if (File.Exists(FilePath))
                            _items = JsonSerializer.Deserialize<List<DocTypeDefinition>>(SecureStorage.ReadAllText(FilePath));
                    }
                    catch { }
                    if (_items == null || _items.Count == 0)
                    {
                        _items = Defaults();
                        Save(_items);
                    }
                    else
                    {
                        var missing = Defaults().Where(d => !_items.Any(x => x.Name.Equals(d.Name, StringComparison.OrdinalIgnoreCase))).ToList();
                        if (missing.Count > 0)
                        {
                            _items.AddRange(missing);
                            Save(_items);
                        }
                    }
                    return _items;
                }
            }
        }

        public static List<string> Names => Items.Select(d => d.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();

        /// <summary>Belegarten wurden gespeichert (z. B. neue Belegart aus einem Plugin) – Auswahllisten neu füllen.</summary>
        public static event EventHandler? Changed;

        public static void Save(IEnumerable<DocTypeDefinition> items)
        {
            var list = items.Where(d => !string.IsNullOrWhiteSpace(d.Name)).ToList();
            lock (Sync)
            {
                _items = list;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    SecureStorage.WriteAllText(FilePath, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
                }
                catch { }
            }
            Changed?.Invoke(null, EventArgs.Empty);
        }

        public static DocTypeDefinition? Get(string? nameOrSynonym)
        {
            if (string.IsNullOrWhiteSpace(nameOrSynonym)) return null;
            var t = nameOrSynonym.Trim();
            return Items.FirstOrDefault(d => d.Name.Equals(t, StringComparison.OrdinalIgnoreCase))
                ?? Items.FirstOrDefault(d => d.Synonyms.Any(s => s.Trim().Equals(t, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>Umschreibung -> festgelegte Belegart (unbekannte Werte bleiben unver\u00E4ndert).</summary>
        public static string? Canonical(string? t) => Get(t)?.Name ?? t?.Trim();

        /// <summary>Belegarten-Bewertung aus Namen und Umschreibungen (Kopfbereich und kurze Zeilen z\u00E4hlen mehr).</summary>
        public static void AddScores(string[] lines, Dictionary<string, double> scores, ISet<string> builtIn) =>
            AddScores(new LineBlock(lines), scores, builtIn);

        private sealed record TermSet(string Culture, (string Type, string Word)[] Words, (string Type, Regex Rx, bool AllLines)[] Terms);
        private static TermSet? _terms;

        /// <summary>Suchbegriffe nur bei geänderten Belegarten/Umschreibungen neu aufbauen (statt bei jedem Beleg).</summary>
        private static (string Type, Regex Rx, bool AllLines)[] Terms(ISet<string> builtIn)
        {
            var words = new List<(string Type, string Word)>();
            foreach (var d in Items)
            {
                if (string.IsNullOrWhiteSpace(d.Name)) continue;
                var ws = d.Synonyms.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                if (!builtIn.Contains(d.Name)) ws.Add(d.Name);
                foreach (var w in ws) words.Add((d.Name, w.Trim()));
            }
            var culture = System.Globalization.CultureInfo.CurrentCulture.Name;
            var cached = _terms;
            if (cached != null && cached.Culture == culture && cached.Words.SequenceEqual(words)) return cached.Terms;
            var terms = words.Select(w => (w.Type,
                new Regex(@"(?<!\p{L})" + Regex.Escape(w.Word) + @"(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                w.Word.IndexOfAny(new[] { LineBlock.Separator, '\r', '\n' }) >= 0)).ToArray();
            _terms = new TermSet(culture, words.ToArray(), terms);
            return terms;
        }

        internal static void AddScores(LineBlock block, Dictionary<string, double> scores, ISet<string> builtIn)
        {
            var terms = Terms(builtIn);
            if (terms.Length == 0) return;
            var lines = block.Lines;
            int n = terms.Length;
            var hit = new bool[lines.Length * n];
            for (int t = 0; t < n; t++)
            {
                if (terms[t].AllLines) block.MarkAll(hit, n, t);
                else block.Mark(terms[t].Rx, hit, n, t);
            }
            for (int i = 0; i < lines.Length; i++)
            {
                double pos = i < 30 ? 1.5 : 0.5;
                for (int t = 0; t < n; t++)
                {
                    if (!hit[i * n + t]) continue;
                    var (type, rx, _) = terms[t];
                    foreach (Match m in rx.Matches(lines[i]))
                        scores[type] = scores.GetValueOrDefault(type) + 4 * pos * DocumentFieldExtractor.MatchFactor(lines[i], m);
                }
            }
        }
    }
}
