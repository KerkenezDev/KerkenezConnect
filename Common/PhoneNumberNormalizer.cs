using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using KerkenezConnect.Models;

namespace KerkenezConnect.Common
{
    /// <summary>
    /// Phone number normalizer and immutable lookup index for SMS/Telephony contact resolution.
    /// Strict matching policy:
    /// 1) Strip BiDi markers and phone extension syntax before checking for letters.
    /// 2) Reject synthetic "Thread #..." addresses and alphanumeric sender IDs.
    /// 3) Exact normalized-digit match first, then trailing 10-digit suffix match ONLY when digit length >= 10.
    /// 4) Deterministic duplicate resolution (exact beats suffix; stable ordinal tie-break on UID/name).
    /// </summary>
    public static class PhoneNumberNormalizer
    {
        public const int SuffixMatchLength = 10;

        public static string Normalize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            // Remove invisible Unicode BiDi direction/isolation markers first
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (IsBidiControlChar(c)) continue;
                sb.Append(c);
            }

            string cleaned = sb.ToString().Trim();
            if (cleaned.Length == 0)
                return string.Empty;

            if (cleaned.StartsWith("Thread #", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            // Strip phone extension syntax BEFORE applying the alphanumeric guard
            cleaned = StripExtensionSuffix(cleaned).Trim();
            if (cleaned.Length == 0)
                return string.Empty;

            // Alphanumeric sender ID guard (e.g., GARANTI, TURKCELL, XBANK)
            foreach (char c in cleaned)
            {
                if (char.IsLetter(c))
                    return string.Empty;
            }

            bool hasLeadingPlus = cleaned.StartsWith('+');
            var digits = new StringBuilder(cleaned.Length);
            foreach (char c in cleaned)
            {
                if (c >= '0' && c <= '9')
                {
                    digits.Append(c);
                }
            }

            if (digits.Length == 0)
                return string.Empty;

            string result = digits.ToString();

            // Canonicalize international "00" dialing prefix (e.g., 0090532... -> 90532...)
            if (!hasLeadingPlus && result.StartsWith("00", StringComparison.Ordinal) && result.Length > 2)
            {
                result = result.Substring(2);
            }

            return result;
        }

        public static bool TryGetSuffix10(string? normalizedDigits, out string suffix10)
        {
            if (!string.IsNullOrEmpty(normalizedDigits) && normalizedDigits.Length >= SuffixMatchLength)
            {
                suffix10 = normalizedDigits.Substring(normalizedDigits.Length - SuffixMatchLength);
                return true;
            }

            suffix10 = string.Empty;
            return false;
        }

        private static bool IsBidiControlChar(char c)
        {
            return c == '\u200E' ||
                   c == '\u200F' ||
                   (c >= '\u202A' && c <= '\u202E') ||
                   (c >= '\u2066' && c <= '\u2069');
        }

        private static string StripExtensionSuffix(string input)
        {
            int cut = input.Length;

            // Explicit semicolon or pause comma delimiters
            int semiIdx = input.IndexOf(';');
            if (semiIdx >= 0 && semiIdx < cut) cut = semiIdx;

            int commaIdx = input.IndexOf(',');
            if (commaIdx >= 0 && commaIdx < cut) cut = commaIdx;

            // Look for "ext", "ext.", "ext " preceded by a digit or separator
            for (int i = 0; i <= cut - 3; i++)
            {
                if ((input[i] == 'e' || input[i] == 'E') &&
                    (input[i + 1] == 'x' || input[i + 1] == 'X') &&
                    (input[i + 2] == 't' || input[i + 2] == 'T'))
                {
                    if (i > 0 && IsPrefixValidForExtension(input, i))
                    {
                        int afterExt = i + 3;
                        if (afterExt < cut && (input[afterExt] == '.' || input[afterExt] == ':' || char.IsWhiteSpace(input[afterExt]) || char.IsDigit(input[afterExt])))
                        {
                            cut = i;
                            break;
                        }
                    }
                }
            }

            // Look for trailing "x<digits>" only when preceded by digits/formatting (never truncate "XBANK")
            if (cut == input.Length)
            {
                for (int i = 1; i < cut - 1; i++)
                {
                    if ((input[i] == 'x' || input[i] == 'X') && IsPrefixValidForExtension(input, i))
                    {
                        bool restAllDigitsOrSpace = true;
                        bool hasDigitAfterX = false;
                        for (int j = i + 1; j < cut; j++)
                        {
                            if (char.IsDigit(input[j]))
                            {
                                hasDigitAfterX = true;
                            }
                            else if (!char.IsWhiteSpace(input[j]) && input[j] != '-')
                            {
                                restAllDigitsOrSpace = false;
                                break;
                            }
                        }

                        if (restAllDigitsOrSpace && hasDigitAfterX)
                        {
                            cut = i;
                            break;
                        }
                    }
                }
            }

            return cut < input.Length ? input.Substring(0, cut) : input;
        }

        private static bool IsPrefixValidForExtension(string s, int index)
        {
            bool sawDigit = false;
            for (int i = 0; i < index; i++)
            {
                if (char.IsLetter(s[i]))
                    return false;
                if (char.IsDigit(s[i]))
                    sawDigit = true;
            }
            return sawDigit;
        }
    }

    public sealed class PhoneLookupIndex
    {
        public static readonly PhoneLookupIndex Empty = new(
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal));

        private readonly Dictionary<string, string> _exactMap;
        private readonly Dictionary<string, string> _suffix10Map;

        private PhoneLookupIndex(Dictionary<string, string> exactMap, Dictionary<string, string> suffix10Map)
        {
            _exactMap = exactMap;
            _suffix10Map = suffix10Map;
        }

        public int ExactCount => _exactMap.Count;

        public static PhoneLookupIndex Build(IEnumerable<ContactEntry>? contacts)
        {
            if (contacts == null) return Empty;

            var sorted = contacts
                .Where(c => c != null && !string.IsNullOrWhiteSpace(c.DisplayName))
                .OrderBy(c => c.Uid ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(c => c.DisplayName, StringComparer.Ordinal)
                .ToList();

            if (sorted.Count == 0) return Empty;

            var exactMap = new Dictionary<string, string>(StringComparer.Ordinal);
            var suffix10Map = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var entry in sorted)
            {
                string name = entry.DisplayName.Trim();
                if (entry.Phones == null) continue;

                foreach (var phone in entry.Phones)
                {
                    if (phone == null) continue;
                    string norm = !string.IsNullOrEmpty(phone.NormalizedDigits)
                        ? phone.NormalizedDigits
                        : PhoneNumberNormalizer.Normalize(phone.RawNumber);

                    if (string.IsNullOrEmpty(norm)) continue;

                    exactMap.TryAdd(norm, name);

                    if (PhoneNumberNormalizer.TryGetSuffix10(norm, out string suffix10))
                    {
                        suffix10Map.TryAdd(suffix10, name);
                    }
                }
            }

            return new PhoneLookupIndex(exactMap, suffix10Map);
        }

        public string? Resolve(string? rawAddress)
        {
            string norm = PhoneNumberNormalizer.Normalize(rawAddress);
            if (string.IsNullOrEmpty(norm))
                return null;

            if (_exactMap.TryGetValue(norm, out string? exactName))
                return exactName;

            if (PhoneNumberNormalizer.TryGetSuffix10(norm, out string suffix10) &&
                _suffix10Map.TryGetValue(suffix10, out string? suffixName))
            {
                return suffixName;
            }

            return null;
        }
    }
}
