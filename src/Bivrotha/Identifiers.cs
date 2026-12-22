using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Bivrotha
{
    /// <summary>Identifier helpers (shared vectors: sdk/conformance.d/dx-sdk-helpers.json, run by every SDK).</summary>
    public static class Identifiers
    {
        static readonly Regex EmailInText = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
        static readonly string[] Sensitive = { "password", "passwd", "secret", "token", "ssn", "cvv", "cvc", "cardnumber", "authorization", "apikey" };

        /// <summary>Trimmed, lower-cased address; for gmail.com and googlemail.com also without dots and +tag. null when it is not an address.</summary>
        public static string? NormalizeEmail(string raw)
        {
            var s = raw.Trim().ToLowerInvariant();
            var at = s.IndexOf('@');
            if (at < 1 || at != s.LastIndexOf('@') || s.Any(char.IsWhiteSpace)) return null;
            var local = s.Substring(0, at);
            var domain = s.Substring(at + 1);
            if (!domain.Contains('.') || domain.StartsWith(".") || domain.EndsWith(".")) return null;
            if (domain == "gmail.com" || domain == "googlemail.com")
            {
                local = local.Split('+')[0].Replace(".", "");
                domain = "gmail.com";
                if (local.Length == 0) return null;
            }
            return local + "@" + domain;
        }

        /// <summary>E.164 (+14155552671) or null. A number without + or 00 needs defaultCallingCode (digits, e.g. "44"); its one leading 0 is dropped, except for code 1.</summary>
        public static string? NormalizePhone(string raw, string? defaultCallingCode = null)
        {
            var s = raw.Trim();
            if (!Regex.IsMatch(s, @"^\+?[0-9\s().-]*$")) return null;
            var digits = new string(s.Where(c => c >= '0' && c <= '9').ToArray());
            if (s.StartsWith("+")) { }
            else if (digits.StartsWith("00")) digits = digits.Substring(2);
            else if (defaultCallingCode != null && Regex.IsMatch(defaultCallingCode, @"^[0-9]{1,3}$"))
                digits = defaultCallingCode + (defaultCallingCode == "1" ? digits : (digits.StartsWith("0") ? digits.Substring(1) : digits));
            else return null;
            return Regex.IsMatch(digits, @"^[1-9][0-9]{7,14}$") ? "+" + digits : null;
        }

        /// <summary>SHA-256 (lower-case hex) of the normalized email or phone ("email" or "phone"), the form ad platforms match on; null when it does not normalize.</summary>
        public static string? HashIdentifier(string kind, string raw, string? defaultCallingCode = null)
        {
            if (kind != "email" && kind != "phone") throw new ArgumentException("kind is email or phone");
            var v = kind == "email" ? NormalizeEmail(raw) : NormalizePhone(raw, defaultCallingCode);
            if (v == null) return null;
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(v)).Select(b => b.ToString("x2")));
        }

        /// <summary>A copy (dictionaries, lists and strings) with sensitive keys set to "[redacted]" and email addresses in text to "[email]".</summary>
        public static object? ScrubPii(object? value)
        {
            switch (value)
            {
                case string s: return EmailInText.Replace(s, "[email]");
                case IDictionary<string, object?> d:
                    return d.ToDictionary(kv => kv.Key, kv =>
                    {
                        var key = kv.Key.ToLowerInvariant().Replace("_", "").Replace("-", "");
                        return Sensitive.Any(key.Contains) ? "[redacted]" : ScrubPii(kv.Value);
                    });
                case IList l when value is not string: return l.Cast<object?>().Select(ScrubPii).ToList();
                default: return value;
            }
        }
    }
}
