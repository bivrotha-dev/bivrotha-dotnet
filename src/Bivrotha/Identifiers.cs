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
        static readonly Regex EmailInText = new Regex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
        // A key is secret by its whole segments (camelCase, _, -, .), never by a substring: max_tokens, token_count,
        // tokenizer and passwordless_enabled are not.
        static readonly HashSet<string> Words = new HashSet<string> { "password", "passwd", "pwd", "passphrase", "secret", "ssn", "cvv", "cvc", "authorization" };
        static readonly HashSet<string> Joined = new HashSet<string> { "apikey", "accesskey", "privatekey", "secretkey", "cardnumber", "cardnum", "accesstoken", "refreshtoken", "idtoken", "authtoken", "apitoken", "bearertoken", "sessiontoken", "csrftoken" };

        static bool SecretKey(string key)
        {
            var seg = Regex.Split(Regex.Replace(key, "([a-z0-9])([A-Z])", "$1 $2"), "[^A-Za-z0-9]+").Where(x => x.Length > 0).Select(x => x.ToLowerInvariant()).ToList();
            if (seg.Count == 1 && seg[0] == "token") return true;
            for (var i = 0; i < seg.Count; i++)
                if (Words.Contains(seg[i]) || Joined.Contains(seg[i]) || (i > 0 && Joined.Contains(seg[i - 1] + seg[i]))) return true;
            return false;
        }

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

        /// <summary>A copy (dictionaries, lists and strings) with secret keys set to "[redacted]" and email addresses in text to "[email]". allow and deny are key names (any case, exact) that are never or always redacted; deny wins.</summary>
        public static object? ScrubPii(object? value, IEnumerable<string>? allow = null, IEnumerable<string>? deny = null)
        {
            var a = new HashSet<string>((allow ?? Array.Empty<string>()).Select(x => x.ToLowerInvariant()));
            var d = new HashSet<string>((deny ?? Array.Empty<string>()).Select(x => x.ToLowerInvariant()));
            return Walk(value, a, d);
        }

        static object? Walk(object? value, HashSet<string> a, HashSet<string> d)
        {
            switch (value)
            {
                case string s: return EmailInText.Replace(s, "[email]");
                case IDictionary<string, object?> m:
                    return m.ToDictionary(kv => kv.Key, kv =>
                    {
                        var l = kv.Key.ToLowerInvariant();
                        return d.Contains(l) || (!a.Contains(l) && SecretKey(kv.Key)) ? "[redacted]" : Walk(kv.Value, a, d);
                    });
                case IList l: return l.Cast<object?>().Select(x => Walk(x, a, d)).ToList();
                default: return value;
            }
        }
    }
}
