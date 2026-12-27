using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using KerkenezConnect.Common;
using KerkenezConnect.Models;
using KerkenezConnect.Services;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class ContactsFoundationTests
    {
        [Fact]
        public void VCardCodec_ParsesVCard21TurkishQuotedPrintableWithSoftBreakAndStripsPhoto()
        {
            string vcard =
                "BEGIN:VCARD\r\n" +
                "VERSION:2.1\r\n" +
                "N;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:=C5=9E=C3=B6f=C3=B6r;=C4=B0=\r\n" +
                "smail;;;\r\n" +
                "FN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:=C4=B0smail =C5=9E=C3=B6f=C3=B6r =C4=9F=C3=BC=C5=9F=C4=B1=C3=B6=C3=A7\r\n" +
                "PHOTO;ENCODING=BASE64;JPEG:/9j/4AAQSkZJRgABAQAAAQABAAD/\r\n" +
                " AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\r\n" +
                " \r\n" +
                "TEL;CELL:+90 532 123 45 67\r\n" +
                "EMAIL;HOME:ismail@example.com\r\n" +
                "ORG;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:Kerkenez Teknoloji;=C4=B0stanbul\r\n" +
                "END:VCARD\r\n";

            var entry = VCardCodec.ParseSingleVCard(vcard, uid: "42", lastModifiedMs: 1700000000123);
            Assert.NotNull(entry);
            Assert.Equal("42", entry!.Uid);
            Assert.Equal(1700000000123, entry.LastModifiedMs);
            Assert.Equal("İsmail Şöför ğüşıöç", entry.DisplayName);
            Assert.Equal("Kerkenez Teknoloji", entry.Organization);
            Assert.Single(entry.Phones);
            Assert.Equal("+90 532 123 45 67", entry.Phones[0].RawNumber);
            Assert.Equal("905321234567", entry.Phones[0].NormalizedDigits);
            Assert.Equal("Mobile", entry.Phones[0].TypeLabel);
            Assert.Single(entry.Emails);
            Assert.Equal("ismail@example.com", entry.Emails[0].Address);
            Assert.Equal("Home", entry.Emails[0].TypeLabel);
        }

        [Fact]
        public void VCardCodec_ParsesVCard30And40WithEscapesFoldingAndFallbackChain()
        {
            string vcard30 =
                "BEGIN:VCARD\r\n" +
                "VERSION:3.0\r\n" +
                "N:Yılmaz\\;Sr.;Ahmet;;;\r\n" +
                "ORG:Acme\\, Inc.;R&D\r\n" +
                "TEL;TYPE=WORK,VOICE:tel:+90 (212) 555-0100 ext. 42\r\n" +
                "item1.PHOTO;VALUE=URI:data:image/jpeg;base64,BBBBBBBB\r\n" +
                "EMAIL;TYPE=WORK:ahmet@acme.example\r\n" +
                "END:VCARD\r\n";

            var entry = VCardCodec.ParseSingleVCard(vcard30, uid: "u-30", lastModifiedMs: 99);
            Assert.NotNull(entry);
            // Fallback from missing FN -> structured N
            Assert.Equal("Ahmet Yılmaz;Sr.", entry!.DisplayName);
            Assert.Equal("Acme, Inc.", entry.Organization);
            Assert.Single(entry.Phones);
            Assert.Equal("902125550100", entry.Phones[0].NormalizedDigits);
            Assert.Equal("Work", entry.Phones[0].TypeLabel);

            string vcard40OrgOnly =
                "BEGIN:VCARD\n" +
                "VERSION:4.0\n" +
                "ORG:Çiçekçim Ltd.\n" +
                "TEL;TYPE=cell:05331112233\n" +
                "TEL;TYPE=home:+90 533 111 22 33\n" + // same normalized digits? No: 0533... vs 90533...
                "TEL;TYPE=work:0533 111 22 33\n" +   // exact dup of first phone -> deduped
                "END:VCARD\n";

            var list = VCardCodec.ParseVCards(vcard40OrgOnly);
            Assert.Single(list);
            Assert.Equal("Çiçekçim Ltd.", list[0].DisplayName);
            Assert.Equal(2, list[0].Phones.Count);
        }

        [Fact]
        public void VCardCodec_ExportToVcf3AndCsvBytes_RoundTripsTurkishCharacters()
        {
            var contacts = new List<ContactEntry>
            {
                new()
                {
                    Uid = "1",
                    DisplayName = "Çağlar Öztürk",
                    Organization = "Güneş, A.Ş.",
                    Phones = new() { new ContactPhone { RawNumber = "+90 532 123 45 67", NormalizedDigits = "905321234567", TypeLabel = "Mobile" } },
                    Emails = new() { new ContactEmail { Address = "caglar@example.com", TypeLabel = "Work" } }
                }
            };

            string vcf = VCardCodec.ExportToVcf3(contacts);
            Assert.Contains("BEGIN:VCARD\r\n", vcf);
            Assert.Contains("VERSION:3.0\r\n", vcf);
            Assert.Contains("END:VCARD\r\n", vcf);

            var reparsed = VCardCodec.ParseVCards(vcf);
            Assert.Single(reparsed);
            Assert.Equal("Çağlar Öztürk", reparsed[0].DisplayName);
            Assert.Equal("Güneş, A.Ş.", reparsed[0].Organization);
            Assert.Equal("905321234567", reparsed[0].Phones[0].NormalizedDigits);
            Assert.Equal("caglar@example.com", reparsed[0].Emails[0].Address);

            byte[] csvBytes = VCardCodec.ExportToCsvBytes(contacts);
            // Starts with UTF-8 BOM for Excel Turkish compatibility
            Assert.True(csvBytes.Length > 3);
            Assert.Equal(0xEF, csvBytes[0]);
            Assert.Equal(0xBB, csvBytes[1]);
            Assert.Equal(0xBF, csvBytes[2]);

            string csvText = Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
            Assert.Contains("\"Güneş, A.Ş.\"", csvText);
            Assert.Contains("Çağlar Öztürk", csvText);
        }

        [Fact]
        public void PhoneNumberNormalizer_HandlesExtensionsBiDiGuardsAndSuffixRules()
        {
            Assert.Equal("905321234567", PhoneNumberNormalizer.Normalize("\u200E+90 (532) 123-45 67\u200F"));
            Assert.Equal("905321234567", PhoneNumberNormalizer.Normalize("0090 532 123 45 67"));
            Assert.Equal("902125550100", PhoneNumberNormalizer.Normalize("+90 212 555 01 00;ext=123"));
            Assert.Equal("5550100", PhoneNumberNormalizer.Normalize("555-0100x42"));
            Assert.Equal("902125550100", PhoneNumberNormalizer.Normalize("+90 212 555 01 00,99"));
            Assert.Equal("112", PhoneNumberNormalizer.Normalize("112"));

            // Alphanumeric senders & synthetic Thread # addresses rejected
            Assert.Equal(string.Empty, PhoneNumberNormalizer.Normalize("GARANTI"));
            Assert.Equal(string.Empty, PhoneNumberNormalizer.Normalize("TURKCELL"));
            Assert.Equal(string.Empty, PhoneNumberNormalizer.Normalize("XBANK"));
            Assert.Equal(string.Empty, PhoneNumberNormalizer.Normalize("Thread #42"));

            // Trailing 10-digit suffix strictly requires >= 10 digits
            Assert.False(PhoneNumberNormalizer.TryGetSuffix10("112", out _));
            Assert.False(PhoneNumberNormalizer.TryGetSuffix10("123456789", out _));
            Assert.True(PhoneNumberNormalizer.TryGetSuffix10("05321234567", out string s10));
            Assert.Equal("5321234567", s10);
        }

        [Fact]
        public void PhoneLookupIndex_ExactBeatsSuffixAndDeterministicTieBreak()
        {
            var contacts = new List<ContactEntry>
            {
                new()
                {
                    Uid = "20",
                    DisplayName = "Zeynep Suffix",
                    Phones = new() { new ContactPhone { RawNumber = "+90 532 123 45 67", NormalizedDigits = "905321234567" } }
                },
                new()
                {
                    Uid = "10",
                    DisplayName = "Ahmet Exact",
                    Phones = new() { new ContactPhone { RawNumber = "05321234567", NormalizedDigits = "05321234567" } }
                },
                new()
                {
                    Uid = "05",
                    DisplayName = "Shortcode Acil",
                    Phones = new() { new ContactPhone { RawNumber = "112", NormalizedDigits = "112" } }
                }
            };

            var index = PhoneLookupIndex.Build(contacts);
            // Exact beats suffix
            Assert.Equal("Ahmet Exact", index.Resolve("0532 123 45 67"));
            Assert.Equal("Zeynep Suffix", index.Resolve("+90 532 123 45 67"));
            // 10-digit suffix match across country code variants
            Assert.Equal("Ahmet Exact", index.Resolve("5321234567"));
            // Shortcode matches exact only
            Assert.Equal("Shortcode Acil", index.Resolve("112"));
            Assert.Null(index.Resolve("90112"));
            // Alphanumeric / synthetic never match
            Assert.Null(index.Resolve("GARANTI"));
            Assert.Null(index.Resolve("Thread #1"));
        }

        [Fact]
        public void ContactsStoreService_DpapiRoundTripNoPlaintextAndDelete()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "kc_contacts_store_" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new ContactsStoreService(tempDir);
                var cache = new DeviceContactsCache
                {
                    DeviceId = "dev-alpha-001",
                    LastSyncedUnixMs = 1700000001000,
                    SyncRevision = 3,
                    Contacts = new()
                    {
                        new ContactEntry
                        {
                            Uid = "99",
                            LastModifiedMs = 12345,
                            DisplayName = "Gizli Kişi",
                            Phones = new() { new ContactPhone { RawNumber = "+905559876543", NormalizedDigits = "905559876543", TypeLabel = "Mobile" } }
                        }
                    }
                };

                Assert.True(store.SaveContacts(cache));
                string datPath = store.GetCacheFilePath(cache.DeviceId);
                Assert.True(File.Exists(datPath));

                // Verify zero plaintext on disk
                byte[] diskBytes = File.ReadAllBytes(datPath);
                string asText = Encoding.UTF8.GetString(diskBytes);
                Assert.DoesNotContain("Gizli Kişi", asText);
                Assert.DoesNotContain("5559876543", asText);

                var loaded = store.LoadContacts(cache.DeviceId);
                Assert.NotNull(loaded);
                Assert.Equal(3, loaded!.SyncRevision);
                Assert.Single(loaded.Contacts);
                Assert.Equal("Gizli Kişi", loaded.Contacts[0].DisplayName);

                Assert.True(store.DeleteContacts(cache.DeviceId));
                Assert.False(File.Exists(datPath));
                Assert.Null(store.LoadContacts(cache.DeviceId));
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
