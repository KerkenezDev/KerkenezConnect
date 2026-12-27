using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using KerkenezConnect.Models;

namespace KerkenezConnect.Common
{
    /// <summary>
    /// Zero-NuGet vCard 2.1 / 3.0 / 4.0 parser and vCard 3.0 / RFC 4180 CSV exporter.
    /// Immediately skips binary/media properties (PHOTO, LOGO, SOUND, KEY) so avatars
    /// are never allocated or retained, and decodes Quoted-Printable into raw bytes
    /// before UTF-8 decoding to preserve Turkish characters accurately.
    /// </summary>
    public static class VCardCodec
    {
        private static readonly HashSet<string> SkippedBinaryProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "PHOTO",
            "LOGO",
            "SOUND",
            "KEY"
        };

        private static readonly byte[] Utf8Bom = { 0xEF, 0xBB, 0xBF };

        public static List<ContactEntry> ParseVCards(string? rawVCards)
        {
            var results = new List<ContactEntry>();
            if (string.IsNullOrWhiteSpace(rawVCards))
                return results;

            string normalized = rawVCards.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');

            var currentBlock = new List<string>();
            bool insideVCard = false;
            int autoIndex = 0;

            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (string.Equals(trimmed, "BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
                {
                    insideVCard = true;
                    currentBlock.Clear();
                    continue;
                }

                if (string.Equals(trimmed, "END:VCARD", StringComparison.OrdinalIgnoreCase))
                {
                    if (insideVCard)
                    {
                        autoIndex++;
                        var parsed = ParseLines(currentBlock, string.Empty, 0, autoIndex.ToString());
                        if (parsed != null)
                        {
                            results.Add(parsed);
                        }
                    }
                    insideVCard = false;
                    currentBlock.Clear();
                    continue;
                }

                if (insideVCard)
                {
                    currentBlock.Add(line);
                }
            }

            return results;
        }

        public static ContactEntry? ParseSingleVCard(string? rawVCard, string uid, long lastModifiedMs)
        {
            if (string.IsNullOrWhiteSpace(rawVCard))
                return null;

            string normalized = rawVCard.Replace("\r\n", "\n").Replace('\r', '\n');
            var rawLines = normalized.Split('\n');
            var bodyLines = new List<string>(rawLines.Length);
            bool sawBegin = false;

            foreach (string line in rawLines)
            {
                string trimmed = line.Trim();
                if (string.Equals(trimmed, "BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
                {
                    sawBegin = true;
                    bodyLines.Clear();
                    continue;
                }
                if (string.Equals(trimmed, "END:VCARD", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (sawBegin || trimmed.Length > 0)
                {
                    bodyLines.Add(line);
                }
            }

            return ParseLines(bodyLines, uid, lastModifiedMs, uid);
        }

        private static ContactEntry? ParseLines(List<string> rawLines, string explicitUid, long lastModifiedMs, string fallbackUid)
        {
            // Step 1: Unfold RFC continuations (leading space/tab) and vCard 2.1 QP soft line breaks ("=\n")
            // while immediately discarding PHOTO/LOGO/SOUND/KEY and all of their continuation lines.
            var logicalLines = UnfoldAndFilterLines(rawLines);
            if (logicalLines.Count == 0)
                return null;

            string? vCardUid = null;
            string? fn = null;
            string? structuredName = null;
            string? org = null;
            string? nickname = null;

            var phones = new List<ContactPhone>();
            var seenPhones = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var emails = new List<ContactEmail>();
            var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var logical in logicalLines)
            {
                if (!TrySplitPropertyLine(logical, out string propName, out string paramsPart, out string rawValue))
                    continue;

                if (SkippedBinaryProperties.Contains(propName))
                    continue;

                bool isQuotedPrintable = HasQuotedPrintableParameter(paramsPart);
                string charset = GetCharsetParameter(paramsPart);
                bool isStructuredN = string.Equals(propName, "N", StringComparison.OrdinalIgnoreCase);

                string value = DecodePropertyValue(rawValue, isQuotedPrintable, charset, unescapeValue: !isStructuredN);

                if (string.Equals(propName, "FN", StringComparison.OrdinalIgnoreCase))
                {
                    string v = value.Trim();
                    if (!string.IsNullOrEmpty(v) && string.IsNullOrEmpty(fn))
                        fn = v;
                }
                else if (isStructuredN)
                {
                    if (string.IsNullOrEmpty(structuredName))
                    {
                        structuredName = ParseStructuredName(value, isQuotedPrintable);
                    }
                }
                else if (string.Equals(propName, "ORG", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(org))
                    {
                        var orgParts = SplitUnescapedSemicolons(value)
                            .Select(p => UnescapeVCardValue(p).Trim())
                            .Where(p => p.Length > 0)
                            .ToList();
                        if (orgParts.Count > 0)
                        {
                            org = orgParts[0];
                        }
                    }
                }
                else if (string.Equals(propName, "NICKNAME", StringComparison.OrdinalIgnoreCase))
                {
                    string v = value.Trim();
                    if (!string.IsNullOrEmpty(v) && string.IsNullOrEmpty(nickname))
                        nickname = v;
                }
                else if (string.Equals(propName, "UID", StringComparison.OrdinalIgnoreCase))
                {
                    string v = value.Trim();
                    if (!string.IsNullOrEmpty(v) && string.IsNullOrEmpty(vCardUid))
                        vCardUid = v;
                }
                else if (string.Equals(propName, "TEL", StringComparison.OrdinalIgnoreCase))
                {
                    string telRaw = StripTelUriPrefix(value).Trim();
                    if (string.IsNullOrEmpty(telRaw)) continue;

                    string norm = PhoneNumberNormalizer.Normalize(telRaw);
                    string dedupKey = !string.IsNullOrEmpty(norm) ? "D:" + norm : "R:" + telRaw;
                    if (seenPhones.Add(dedupKey))
                    {
                        phones.Add(new ContactPhone
                        {
                            RawNumber = telRaw,
                            NormalizedDigits = norm,
                            TypeLabel = ExtractTypeLabel(paramsPart, isEmail: false)
                        });
                    }
                }
                else if (string.Equals(propName, "EMAIL", StringComparison.OrdinalIgnoreCase))
                {
                    string email = value.Trim();
                    if (string.IsNullOrEmpty(email)) continue;
                    if (seenEmails.Add(email))
                    {
                        emails.Add(new ContactEmail
                        {
                            Address = email,
                            TypeLabel = ExtractTypeLabel(paramsPart, isEmail: true)
                        });
                    }
                }
            }

            string displayName = FirstNonEmpty(
                fn,
                structuredName,
                org,
                nickname,
                phones.FirstOrDefault()?.RawNumber,
                emails.FirstOrDefault()?.Address);

            if (string.IsNullOrEmpty(displayName) && phones.Count == 0 && emails.Count == 0)
                return null;

            string finalUid = !string.IsNullOrWhiteSpace(explicitUid)
                ? explicitUid.Trim()
                : (!string.IsNullOrWhiteSpace(vCardUid) ? vCardUid : fallbackUid);

            return new ContactEntry
            {
                Uid = finalUid,
                LastModifiedMs = lastModifiedMs,
                DisplayName = string.IsNullOrEmpty(displayName) ? "(Unnamed Contact)" : displayName,
                Organization = org ?? string.Empty,
                Phones = phones,
                Emails = emails
            };
        }

        private static List<string> UnfoldAndFilterLines(List<string> rawLines)
        {
            var result = new List<string>(rawLines.Count);
            bool skippingBinary = false;
            bool currentIsQuotedPrintable = false;
            bool previousEndedWithSoftBreak = false;

            foreach (string rawLine in rawLines)
            {
                if (rawLine.Length == 0)
                {
                    // Empty line terminates any folded binary block / QP soft break safely
                    skippingBinary = false;
                    previousEndedWithSoftBreak = false;
                    currentIsQuotedPrintable = false;
                    continue;
                }

                bool isRfcContinuation = rawLine[0] == ' ' || rawLine[0] == '\t';

                if (skippingBinary)
                {
                    if (isRfcContinuation || previousEndedWithSoftBreak)
                    {
                        previousEndedWithSoftBreak = rawLine.EndsWith('=');
                        continue;
                    }
                    skippingBinary = false;
                    previousEndedWithSoftBreak = false;
                }

                if (result.Count > 0 && (isRfcContinuation || (currentIsQuotedPrintable && previousEndedWithSoftBreak)))
                {
                    if (isRfcContinuation)
                    {
                        result[result.Count - 1] += rawLine.Substring(1);
                    }
                    else
                    {
                        // Remove trailing '=' soft break from previous segment before appending
                        string prev = result[result.Count - 1];
                        if (prev.EndsWith('='))
                        {
                            prev = prev.Substring(0, prev.Length - 1);
                        }
                        result[result.Count - 1] = prev + rawLine;
                    }
                    previousEndedWithSoftBreak = currentIsQuotedPrintable && rawLine.EndsWith('=');
                    continue;
                }

                // Start of a new property line
                if (TrySplitPropertyLine(rawLine, out string propName, out string paramsPart, out _))
                {
                    if (SkippedBinaryProperties.Contains(propName))
                    {
                        skippingBinary = true;
                        currentIsQuotedPrintable = HasQuotedPrintableParameter(paramsPart);
                        previousEndedWithSoftBreak = rawLine.EndsWith('=');
                        continue;
                    }

                    currentIsQuotedPrintable = HasQuotedPrintableParameter(paramsPart);
                    previousEndedWithSoftBreak = currentIsQuotedPrintable && rawLine.EndsWith('=');
                    result.Add(rawLine);
                }
                else
                {
                    currentIsQuotedPrintable = false;
                    previousEndedWithSoftBreak = false;
                }
            }

            return result;
        }

        private static bool TrySplitPropertyLine(string line, out string propName, out string paramsPart, out string valuePart)
        {
            propName = string.Empty;
            paramsPart = string.Empty;
            valuePart = string.Empty;

            // Locate first ':' outside double quotes
            bool inQuotes = false;
            int colonIdx = -1;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"') inQuotes = !inQuotes;
                else if (c == ':' && !inQuotes)
                {
                    colonIdx = i;
                    break;
                }
            }

            if (colonIdx <= 0) return false;

            string left = line.Substring(0, colonIdx);
            valuePart = line.Substring(colonIdx + 1);

            int semiIdx = left.IndexOf(';');
            string rawName = semiIdx >= 0 ? left.Substring(0, semiIdx) : left;
            paramsPart = semiIdx >= 0 ? left.Substring(semiIdx + 1) : string.Empty;

            // Strip optional vCard group prefix (e.g., "item1.TEL" -> "TEL")
            int dotIdx = rawName.LastIndexOf('.');
            propName = (dotIdx >= 0 ? rawName.Substring(dotIdx + 1) : rawName).Trim();
            return propName.Length > 0;
        }

        private static bool HasQuotedPrintableParameter(string paramsPart)
        {
            if (string.IsNullOrEmpty(paramsPart)) return false;
            foreach (string token in paramsPart.Split(';'))
            {
                string t = token.Trim();
                if (string.Equals(t, "QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (t.StartsWith("ENCODING=", StringComparison.OrdinalIgnoreCase))
                {
                    string val = t.Substring("ENCODING=".Length).Trim().Trim('"');
                    if (string.Equals(val, "QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        private static string GetCharsetParameter(string paramsPart)
        {
            if (string.IsNullOrEmpty(paramsPart)) return "UTF-8";
            foreach (string token in paramsPart.Split(';'))
            {
                string t = token.Trim();
                if (t.StartsWith("CHARSET=", StringComparison.OrdinalIgnoreCase))
                {
                    return t.Substring("CHARSET=".Length).Trim().Trim('"');
                }
            }
            return "UTF-8";
        }

        private static string DecodePropertyValue(string rawValue, bool isQuotedPrintable, string charset, bool unescapeValue)
        {
            string decoded = isQuotedPrintable
                ? DecodeQuotedPrintableToString(rawValue, charset)
                : rawValue;

            return unescapeValue ? UnescapeVCardValue(decoded) : decoded;
        }

        private static string DecodeQuotedPrintableToString(string input, string charset)
        {
            var bytes = new List<byte>(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '=')
                {
                    if (i + 2 < input.Length &&
                        TryHexVal(input[i + 1], out int hi) &&
                        TryHexVal(input[i + 2], out int lo))
                    {
                        bytes.Add((byte)((hi << 4) | lo));
                        i += 2;
                    }
                    else if (i == input.Length - 1)
                    {
                        // Trailing soft line break '='
                        break;
                    }
                    else
                    {
                        bytes.Add((byte)'=');
                    }
                }
                else if (c < 128)
                {
                    bytes.Add((byte)c);
                }
                else
                {
                    bytes.AddRange(Encoding.UTF8.GetBytes(new[] { c }));
                }
            }

            Encoding enc = ResolveEncoding(charset);
            return enc.GetString(bytes.ToArray());
        }

        private static Encoding ResolveEncoding(string charset)
        {
            if (string.IsNullOrWhiteSpace(charset) ||
                string.Equals(charset, "UTF-8", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(charset, "UTF8", StringComparison.OrdinalIgnoreCase))
            {
                return Encoding.UTF8;
            }

            try
            {
                return Encoding.GetEncoding(charset);
            }
            catch
            {
                return Encoding.UTF8;
            }
        }

        private static bool TryHexVal(char c, out int val)
        {
            if (c >= '0' && c <= '9') { val = c - '0'; return true; }
            if (c >= 'A' && c <= 'F') { val = c - 'A' + 10; return true; }
            if (c >= 'a' && c <= 'f') { val = c - 'a' + 10; return true; }
            val = 0;
            return false;
        }

        private static string ParseStructuredName(string rawDecodedN, bool alreadyQpDecoded)
        {
            // N format: Family;Given;Additional;Prefix;Suffix
            var parts = SplitUnescapedSemicolons(rawDecodedN);
            string GetPart(int idx)
            {
                if (idx >= parts.Count) return string.Empty;
                string p = parts[idx];
                return (alreadyQpDecoded ? p : UnescapeVCardValue(p)).Trim();
            }

            string family = GetPart(0);
            string given = GetPart(1);
            string additional = GetPart(2);
            string prefix = GetPart(3);
            string suffix = GetPart(4);

            var pieces = new[] { prefix, given, additional, family, suffix }
                .Where(p => !string.IsNullOrWhiteSpace(p));
            return string.Join(" ", pieces);
        }

        private static List<string> SplitUnescapedSemicolons(string input)
        {
            var parts = new List<string>();
            var sb = new StringBuilder(input.Length);
            bool escaped = false;

            foreach (char c in input)
            {
                if (escaped)
                {
                    sb.Append('\\').Append(c);
                    escaped = false;
                }
                else if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == ';')
                {
                    parts.Add(sb.ToString());
                    sb.Clear();
                }
                else
                {
                    sb.Append(c);
                }
            }

            if (escaped) sb.Append('\\');
            parts.Add(sb.ToString());
            return parts;
        }

        private static string UnescapeVCardValue(string input)
        {
            if (input.IndexOf('\\') < 0) return input;

            var sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '\\' && i + 1 < input.Length)
                {
                    char next = input[i + 1];
                    switch (next)
                    {
                        case ',': sb.Append(','); i++; break;
                        case ';': sb.Append(';'); i++; break;
                        case '\\': sb.Append('\\'); i++; break;
                        case 'n':
                        case 'N': sb.Append('\n'); i++; break;
                        default: sb.Append(next); i++; break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static string StripTelUriPrefix(string value)
        {
            if (value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
            {
                return value.Substring(4);
            }
            return value;
        }

        private static string ExtractTypeLabel(string paramsPart, bool isEmail)
        {
            if (string.IsNullOrEmpty(paramsPart)) return "Other";

            string upper = paramsPart.ToUpperInvariant();
            if (!isEmail)
            {
                if (upper.Contains("CELL") || upper.Contains("MOBILE")) return "Mobile";
                if (upper.Contains("WORK")) return "Work";
                if (upper.Contains("HOME")) return "Home";
                if (upper.Contains("FAX")) return "Fax";
                return "Other";
            }
            else
            {
                if (upper.Contains("WORK")) return "Work";
                if (upper.Contains("HOME")) return "Home";
                return "Other";
            }
        }

        private static string FirstNonEmpty(params string?[] candidates)
        {
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c)) return c.Trim();
            }
            return string.Empty;
        }

        // ==================== Exporters ====================

        public static string ExportToVcf3(IEnumerable<ContactEntry> contacts)
        {
            var sb = new StringBuilder();
            foreach (var c in contacts)
            {
                if (c == null) continue;
                AppendFoldedLine(sb, "BEGIN:VCARD");
                AppendFoldedLine(sb, "VERSION:3.0");
                if (!string.IsNullOrWhiteSpace(c.Uid))
                {
                    AppendFoldedLine(sb, "UID:" + EscapeVCardValue(c.Uid));
                }
                string fn = string.IsNullOrWhiteSpace(c.DisplayName) ? "(Unnamed Contact)" : c.DisplayName.Trim();
                AppendFoldedLine(sb, "FN:" + EscapeVCardValue(fn));
                AppendFoldedLine(sb, "N:;" + EscapeVCardValue(fn) + ";;;");

                if (!string.IsNullOrWhiteSpace(c.Organization))
                {
                    AppendFoldedLine(sb, "ORG:" + EscapeVCardValue(c.Organization.Trim()));
                }

                if (c.Phones != null)
                {
                    foreach (var p in c.Phones)
                    {
                        if (p == null || string.IsNullOrWhiteSpace(p.RawNumber)) continue;
                        string typeToken = MapPhoneTypeToken(p.TypeLabel);
                        AppendFoldedLine(sb, $"TEL;TYPE={typeToken}:{EscapeVCardValue(p.RawNumber.Trim())}");
                    }
                }

                if (c.Emails != null)
                {
                    foreach (var em in c.Emails)
                    {
                        if (em == null || string.IsNullOrWhiteSpace(em.Address)) continue;
                        string typeToken = MapEmailTypeToken(em.TypeLabel);
                        AppendFoldedLine(sb, $"EMAIL;TYPE={typeToken}:{EscapeVCardValue(em.Address.Trim())}");
                    }
                }

                AppendFoldedLine(sb, "END:VCARD");
            }
            return sb.ToString();
        }

        public static string ExportToCsv(IEnumerable<ContactEntry> contacts)
        {
            var sb = new StringBuilder();
            sb.Append("Display Name,Organization,Phone 1,Phone 2,Email 1,Email 2,UID\r\n");

            foreach (var c in contacts)
            {
                if (c == null) continue;
                string p1 = c.Phones != null && c.Phones.Count > 0 ? c.Phones[0].RawNumber : string.Empty;
                string p2 = c.Phones != null && c.Phones.Count > 1 ? c.Phones[1].RawNumber : string.Empty;
                string e1 = c.Emails != null && c.Emails.Count > 0 ? c.Emails[0].Address : string.Empty;
                string e2 = c.Emails != null && c.Emails.Count > 1 ? c.Emails[1].Address : string.Empty;

                sb.Append(EscapeCsvField(c.DisplayName)).Append(',')
                  .Append(EscapeCsvField(c.Organization)).Append(',')
                  .Append(EscapeCsvField(p1)).Append(',')
                  .Append(EscapeCsvField(p2)).Append(',')
                  .Append(EscapeCsvField(e1)).Append(',')
                  .Append(EscapeCsvField(e2)).Append(',')
                  .Append(EscapeCsvField(c.Uid))
                  .Append("\r\n");
            }

            return sb.ToString();
        }

        public static byte[] ExportToCsvBytes(IEnumerable<ContactEntry> contacts)
        {
            byte[] body = Encoding.UTF8.GetBytes(ExportToCsv(contacts));
            byte[] output = new byte[Utf8Bom.Length + body.Length];
            Buffer.BlockCopy(Utf8Bom, 0, output, 0, Utf8Bom.Length);
            Buffer.BlockCopy(body, 0, output, Utf8Bom.Length, body.Length);
            return output;
        }

        private static string EscapeVCardValue(string value)
        {
            return value
                .Replace("\\", "\\\\")
                .Replace("\r\n", "\\n")
                .Replace("\n", "\\n")
                .Replace("\r", "\\n")
                .Replace(";", "\\;")
                .Replace(",", "\\,");
        }

        private static void AppendFoldedLine(StringBuilder sb, string line)
        {
            // RFC 2426 line folding at 75 UTF-8 octets without splitting multi-byte UTF-8 sequences
            const int maxOctets = 75;
            if (Encoding.UTF8.GetByteCount(line) <= maxOctets)
            {
                sb.Append(line).Append("\r\n");
                return;
            }

            int currentOctets = 0;
            bool firstChunk = true;
            for (int i = 0; i < line.Length; i++)
            {
                int charLen = 1;
                if (char.IsHighSurrogate(line[i]) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1]))
                {
                    charLen = 2;
                }

                string glyph = line.Substring(i, charLen);
                int glyphBytes = Encoding.UTF8.GetByteCount(glyph);
                int limit = firstChunk ? maxOctets : maxOctets - 1;

                if (currentOctets + glyphBytes > limit && currentOctets > 0)
                {
                    sb.Append("\r\n ");
                    currentOctets = 0;
                    firstChunk = false;
                }

                sb.Append(glyph);
                currentOctets += glyphBytes;
                if (charLen == 2) i++;
            }

            sb.Append("\r\n");
        }

        private static string EscapeCsvField(string? value)
        {
            string s = value ?? string.Empty;
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            {
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            }
            return s;
        }

        private static string MapPhoneTypeToken(string? typeLabel)
        {
            if (string.Equals(typeLabel, "Mobile", StringComparison.OrdinalIgnoreCase)) return "CELL";
            if (string.Equals(typeLabel, "Work", StringComparison.OrdinalIgnoreCase)) return "WORK";
            if (string.Equals(typeLabel, "Home", StringComparison.OrdinalIgnoreCase)) return "HOME";
            if (string.Equals(typeLabel, "Fax", StringComparison.OrdinalIgnoreCase)) return "FAX";
            return "VOICE";
        }

        private static string MapEmailTypeToken(string? typeLabel)
        {
            if (string.Equals(typeLabel, "Work", StringComparison.OrdinalIgnoreCase)) return "WORK,INTERNET";
            if (string.Equals(typeLabel, "Home", StringComparison.OrdinalIgnoreCase)) return "HOME,INTERNET";
            return "INTERNET";
        }
    }
}
