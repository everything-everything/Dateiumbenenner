using System;
using System.Collections.Generic;
using System.Linq;
using Dateiumbenenner.Engine;

namespace Dateiumbenenner
{
    public partial class MainWindow
    {
        private sealed class MainCompanyEvidence(string text) : ICompanyEvidence
        {
            private readonly Dictionary<string, IReadOnlyList<DocumentPositionTransfer.Span>> _hits = new(StringComparer.OrdinalIgnoreCase);
            public IReadOnlyList<DocumentPositionTransfer.Span> Hits(string name)
            {
                if (!_hits.TryGetValue(name, out var hits)) _hits[name] = hits = DocumentPositionTransfer.FindTerms(text, name);
                return hits;
            }
            public bool InText(string? name) => !string.IsNullOrWhiteSpace(name) && Hits(name).Count > 0;
            public bool IsCompanyCandidate(string? name) => !string.IsNullOrWhiteSpace(name) && !IsNoiseCandidate(name)
                && !CompanyExclusions.IsExcluded(name) && !CompanyMatcher.IsQuantity(name);
            public bool HasCompanyEvidence(string? name) => IsCompanyCandidate(name) && InText(name);
            public bool HasCompleteCompanyName(string name) => CompanyIdentityEvidence.EndsInLegalForm(name);
        }

        internal static string? PickDocumentCompany(List<string> names, string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            CompanyIdentityEvidence.AddSupportedAbbreviations(names, text);
            return CompanyRoleDecision.Evaluate(text, names, new MainCompanyEvidence(text), forDocument: true).Selected;
        }

        internal static CompanyRoleDecision TransferDecision(DocumentMetadata item, string target)
        {
            string text = item.FullText ?? "";
            return CompanyRoleDecision.ForTarget(text, item.CompanyCandidates.Append(item.CompanyName).Append(item.DetectedCompany), target, new MainCompanyEvidence(text));
        }
    }
}