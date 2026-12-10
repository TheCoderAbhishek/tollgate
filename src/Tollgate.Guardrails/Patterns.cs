using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Tollgate.Guardrails;

/// <summary>The entity types of the placeholders (PRD section 14, secrets and personal data).</summary>
public static class EntityTypes
{
    public const string Email = "EMAIL", Phone = "PHONE", Iban = "IBAN", Card = "CARD", Ip = "IP", Person = "PERSON", Secret = "SECRET";
    public static readonly IReadOnlyList<string> Patterns = [Email, Phone, Iban, Card, Ip];
}

/// <summary>A detected value: its place in the text, its type and, for secrets, what kind of credential it looks like.</summary>
public readonly record struct Finding(int Start, int End, string Type, string? Kind = null)
{
    public int Length => End - Start;
    public bool Overlaps(Finding other) => Start < other.End && other.Start < End;
}

/// <summary>
/// Credentials by known formats, private-key markers and an entropy check (FR-GR-01). Deterministic: no model. Every
/// expression has a time limit, so a pathological input fails the guardrail (and its failure setting applies) instead of
/// holding a thread.
/// </summary>
public static class SecretDetector
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(250);
    private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    // Known formats, most specific first. Each matches the credential itself, without its surroundings.
    private static readonly (string Kind, Regex Pattern)[] Known =
    [
        ("private_key", new(@"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY(?: BLOCK)?-----[\s\S]{1,16384}?-----END (?:[A-Z0-9]+ )*PRIVATE KEY(?: BLOCK)?-----", Options, Limit)),
        // a key pasted without its end marker is still a key
        ("private_key", new(@"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY(?: BLOCK)?-----(?:\s*[A-Za-z0-9+/=]{16,}){1,256}", Options, Limit)),
        ("aws_access_key_id", new(@"(?<![A-Za-z0-9])(?:AKIA|ASIA|AGPA|AIDA|AROA|ANPA|ANVA|AIPA)[A-Z0-9]{16}(?![A-Za-z0-9])", Options, Limit)),
        ("github_token", new(@"(?<![A-Za-z0-9_])(?:gh[pousr]_[A-Za-z0-9]{36,255}|github_pat_[A-Za-z0-9_]{60,255})(?![A-Za-z0-9_])", Options, Limit)),
        ("gitlab_token", new(@"(?<![A-Za-z0-9_-])glpat-[A-Za-z0-9_-]{20,255}", Options, Limit)),
        ("anthropic_key", new(@"(?<![A-Za-z0-9_-])sk-ant-[A-Za-z0-9_-]{20,255}", Options, Limit)),
        ("openai_key", new(@"(?<![A-Za-z0-9_-])sk-(?:proj-|svcacct-|admin-)?[A-Za-z0-9_-]{20,255}", Options, Limit)),
        ("slack_token", new(@"(?<![A-Za-z0-9-])xox[abposr]-[A-Za-z0-9-]{10,255}", Options, Limit)),
        ("stripe_key", new(@"(?<![A-Za-z0-9_])(?:sk|rk)_(?:live|test)_[A-Za-z0-9]{16,255}", Options, Limit)),
        ("google_api_key", new(@"(?<![A-Za-z0-9_-])AIza[0-9A-Za-z_-]{35}(?![0-9A-Za-z_-])", Options, Limit)),
        ("huggingface_token", new(@"(?<![A-Za-z0-9_])hf_[A-Za-z0-9]{34,255}(?![A-Za-z0-9])", Options, Limit)),
        ("npm_token", new(@"(?<![A-Za-z0-9_])npm_[A-Za-z0-9]{36}(?![A-Za-z0-9])", Options, Limit)),
        ("sendgrid_key", new(@"(?<![A-Za-z0-9])SG\.[A-Za-z0-9_-]{22}\.[A-Za-z0-9_-]{43}(?![A-Za-z0-9_-])", Options, Limit)),
        ("tollgate_key", new(@"(?<![A-Za-z0-9_])tg_[0-9A-Za-z]{43}(?![0-9A-Za-z])", Options, Limit)),
        ("jwt", new(@"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}", Options, Limit)),
        ("azure_storage_key", new(@"(?<=AccountKey=)[A-Za-z0-9+/]{40,}={0,2}", Options, Limit)),
        // the password of a connection string written as a URL: scheme://user:password@host
        ("url_password", new(@"(?<=\b[A-Za-z][A-Za-z0-9+.-]{1,20}://[^\s:/@]{1,64}:)[^\s@/]{3,128}(?=@)", Options, Limit)),
    ];

    // A value written next to a word that names a credential: password=..., "apiKey": "...", token: ...
    private static readonly Regex Assigned = new(
        @"(?i)(?<![A-Za-z0-9])(?:password|passwd|pwd|passphrase|secret|client[_-]?secret|api[_-]?key|access[_-]?key|secret[_-]?key|auth[_-]?token|access[_-]?token|refresh[_-]?token|token|private[_-]?key)[""']?[ \t]*(?:=|:|=>)[ \t]*[""']?(?<value>[^\s""'`,;)}\]]{8,200})",
        Options, Limit);

    private static readonly Regex Bearer = new(@"(?i)(?<![A-Za-z0-9])(?:Bearer|Basic)[ \t]+(?<value>[A-Za-z0-9._~+/-]{16,}=*)", Options, Limit);

    // a long run of key-like characters, kept only if its entropy is high (base64 keys, random tokens)
    private static readonly Regex LongToken = new(@"(?<![A-Za-z0-9+/_=-])[A-Za-z0-9+/_=-]{32,512}(?![A-Za-z0-9+/_=-])", Options, Limit);

    private static readonly Regex DottedIdentifier = new(@"^[A-Za-z_$][A-Za-z0-9_$]*(?:\.[A-Za-z_$][A-Za-z0-9_$]*|\(\))+$", Options, Limit);
    private static readonly Regex EnvName = new(@"^[A-Z][A-Z0-9_]*$", Options, Limit);
    private static readonly string[] NotSecrets = ["your", "example", "placeholder", "xxxx", "****", "changeme", "redacted", "dummy", "sample", "<secret", "process.env", "os.environ", "getenv"];

    /// <summary>Every credential in <paramref name="text"/>, without overlaps.</summary>
    public static List<Finding> Find(string text)
    {
        var found = new List<Finding>();
        if (string.IsNullOrEmpty(text)) return found;
        foreach (var (kind, pattern) in Known)
            foreach (Match m in pattern.Matches(text))
                Add(found, new Finding(m.Index, m.Index + m.Length, EntityTypes.Secret, kind));
        foreach (Match m in Assigned.Matches(text))
        {
            var v = m.Groups["value"];
            if (LooksSecret(v.Value, minEntropy: 2.5)) Add(found, new Finding(v.Index, v.Index + v.Length, EntityTypes.Secret, "assigned_secret"));
        }
        foreach (Match m in Bearer.Matches(text))
        {
            var v = m.Groups["value"];
            if (LooksSecret(v.Value, minEntropy: 3.0)) Add(found, new Finding(v.Index, v.Index + v.Length, EntityTypes.Secret, "bearer_token"));
        }
        foreach (Match m in LongToken.Matches(text))
            if (IsRandomToken(m.Value)) Add(found, new Finding(m.Index, m.Index + m.Length, EntityTypes.Secret, "high_entropy_token"));
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found;
    }

    private static void Add(List<Finding> found, Finding f)
    {
        foreach (var other in found)
            if (other.Overlaps(f)) return; // earlier rules are more specific
        found.Add(f);
    }

    /// <summary>A value next to a credential word: not a reference to a variable, not a placeholder, and not too regular.</summary>
    internal static bool LooksSecret(string value, double minEntropy)
    {
        if (value.Length < 8 || value[0] is '$' or '{' or '<' or '%' or '[') return false;
        if (DottedIdentifier.IsMatch(value) || EnvName.IsMatch(value)) return false;
        var lower = value.ToLowerInvariant();
        foreach (var marker in NotSecrets)
            if (lower.Contains(marker, StringComparison.Ordinal)) return false;
        return Entropy(value) >= minEntropy;
    }

    /// <summary>A random-looking token: upper and lower case letters and digits, and at least 4.2 bits of entropy per character.</summary>
    internal static bool IsRandomToken(string value)
    {
        int upper = 0, lower = 0, digits = 0;
        foreach (var c in value)
        {
            if (char.IsAsciiLetterUpper(c)) upper++;
            else if (char.IsAsciiLetterLower(c)) lower++;
            else if (char.IsAsciiDigit(c)) digits++;
        }
        return upper > 0 && lower > 0 && digits >= 2 && Entropy(value) >= 4.2;
    }

    /// <summary>Shannon entropy in bits per character.</summary>
    internal static double Entropy(string value)
    {
        if (value.Length == 0) return 0;
        var counts = new Dictionary<char, int>();
        foreach (var c in value) counts[c] = counts.GetValueOrDefault(c) + 1;
        double h = 0;
        foreach (var n in counts.Values)
        {
            var p = (double)n / value.Length;
            h -= p * Math.Log2(p);
        }
        return h;
    }
}

/// <summary>
/// Structured personal data by pattern, validated by checksum where one exists (FR-GR-02): e-mail addresses, phone numbers,
/// IBANs (country length and mod-97 check digits), payment card numbers (Luhn and issuer prefix) and IP addresses.
/// </summary>
public static class PiiDetector
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(250);
    private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly Regex Email = new(
        @"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,24}(?![A-Za-z0-9-])", Options, Limit);
    private static readonly Regex IbanStart = new(@"(?<![A-Za-z0-9])[A-Z]{2}[0-9]{2}(?=[ ]?[A-Z0-9])", Options, Limit);
    private static readonly Regex CardCandidate = new(@"(?<![\d+.,-])\d(?:[ -]?\d){12,18}(?![\d])", Options, Limit);
    private static readonly Regex Ipv4 = new(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?!\d|\.\d)", Options, Limit);
    private static readonly Regex Ipv6 = new(@"(?<![A-Za-z0-9:.])[0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7}(?![A-Za-z0-9:])", Options, Limit);
    private static readonly Regex PhoneCandidate = new(@"(?<![\w+/.-])(?:\+|\(?)\d[\d ().-]{5,24}\d(?![\w/]|[.-]\d)", Options, Limit);
    private static readonly Regex UsPhone = new(@"^\(?[2-9]\d{2}\)?[ .-]?[2-9]\d{2}[ .-]\d{4}$", Options, Limit);
    private static readonly Regex DateLike = new(@"^\d{1,4}[./-]\d{1,2}[./-]\d{1,4}$", Options, Limit);

    /// <summary>Lengths of IBANs per country (the IBAN registry, SWIFT).</summary>
    private static readonly Dictionary<string, int> IbanLengths = new(StringComparer.Ordinal)
    {
        ["AD"] = 24, ["AE"] = 23, ["AL"] = 28, ["AT"] = 20, ["AZ"] = 28, ["BA"] = 20, ["BE"] = 16, ["BG"] = 22, ["BH"] = 22,
        ["BR"] = 29, ["BY"] = 28, ["CH"] = 21, ["CR"] = 22, ["CY"] = 28, ["CZ"] = 24, ["DE"] = 22, ["DK"] = 18, ["DO"] = 28,
        ["EE"] = 20, ["EG"] = 29, ["ES"] = 24, ["FI"] = 18, ["FO"] = 18, ["FR"] = 27, ["GB"] = 22, ["GE"] = 22, ["GI"] = 23,
        ["GL"] = 18, ["GR"] = 27, ["GT"] = 28, ["HR"] = 21, ["HU"] = 28, ["IE"] = 22, ["IL"] = 23, ["IQ"] = 23, ["IS"] = 26,
        ["IT"] = 27, ["JO"] = 30, ["KW"] = 30, ["KZ"] = 20, ["LB"] = 28, ["LC"] = 32, ["LI"] = 21, ["LT"] = 20, ["LU"] = 20,
        ["LV"] = 21, ["MC"] = 27, ["MD"] = 24, ["ME"] = 22, ["MK"] = 19, ["MR"] = 27, ["MT"] = 31, ["MU"] = 30, ["NL"] = 18,
        ["NO"] = 15, ["PK"] = 24, ["PL"] = 28, ["PS"] = 29, ["PT"] = 25, ["QA"] = 29, ["RO"] = 24, ["RS"] = 22, ["SA"] = 24,
        ["SC"] = 31, ["SE"] = 24, ["SI"] = 19, ["SK"] = 24, ["SM"] = 27, ["ST"] = 25, ["SV"] = 28, ["TL"] = 23, ["TN"] = 24,
        ["TR"] = 26, ["UA"] = 29, ["VA"] = 22, ["VG"] = 24, ["XK"] = 20,
    };

    /// <summary>Personal data of the given types in <paramref name="text"/>, without overlaps (IBAN, card, e-mail, IP, phone in that priority).</summary>
    public static List<Finding> Find(string text, IReadOnlySet<string> types)
    {
        var found = new List<Finding>();
        if (string.IsNullOrEmpty(text)) return found;
        if (types.Contains(EntityTypes.Iban)) FindIbans(text, found);
        if (types.Contains(EntityTypes.Card))
            foreach (Match m in CardCandidate.Matches(text))
                if (IsCard(m.Value)) Add(found, new Finding(m.Index, m.Index + m.Length, EntityTypes.Card));
        if (types.Contains(EntityTypes.Email))
            foreach (Match m in Email.Matches(text))
                if (IsEmail(m.Value)) Add(found, new Finding(m.Index, m.Index + m.Length, EntityTypes.Email));
        if (types.Contains(EntityTypes.Ip))
        {
            foreach (Match m in Ipv4.Matches(text))
                if (IsIpv4(m.Value)) Add(found, new Finding(m.Index, m.Index + m.Length, EntityTypes.Ip));
            foreach (Match m in Ipv6.Matches(text))
                if (IsIpv6(m.Value)) Add(found, new Finding(m.Index, m.Index + m.Length, EntityTypes.Ip));
        }
        if (types.Contains(EntityTypes.Phone))
            foreach (Match m in PhoneCandidate.Matches(text))
                if (LongestPhone(m.Value) is { } length) Add(found, new Finding(m.Index, m.Index + length, EntityTypes.Phone));
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found;
    }

    private static void Add(List<Finding> found, Finding f)
    {
        foreach (var other in found)
            if (other.Overlaps(f)) return;
        found.Add(f);
    }

    /// <summary>
    /// An IBAN is read from its country code for exactly the length of that country, in groups of up to four separated by
    /// single spaces or none, and must end at a word boundary and pass the mod-97 check.
    /// </summary>
    private static void FindIbans(string text, List<Finding> found)
    {
        foreach (Match m in IbanStart.Matches(text))
        {
            if (!IbanLengths.TryGetValue(m.Value[..2], out var length)) continue;
            var chars = new System.Text.StringBuilder(length);
            var i = m.Index;
            var sinceSpace = 0;
            while (i < text.Length && chars.Length < length)
            {
                var c = text[i];
                if (char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)) { chars.Append(c); sinceSpace++; i++; }
                else if (c == ' ' && sinceSpace == 4 && i + 1 < text.Length && char.IsAsciiLetterOrDigit(text[i + 1])) { sinceSpace = 0; i++; }
                else break;
            }
            if (chars.Length != length || (i < text.Length && char.IsAsciiLetterOrDigit(text[i]))) continue;
            if (IsIban(chars.ToString())) Add(found, new Finding(m.Index, i, EntityTypes.Iban));
        }
    }

    internal static bool IsIban(string value)
    {
        var s = value.Replace(" ", "", StringComparison.Ordinal);
        if (s.Length < 15 || !IbanLengths.TryGetValue(s[..2], out var length) || s.Length != length) return false;
        var moved = s[4..] + s[..4];
        var digits = new System.Text.StringBuilder(moved.Length * 2);
        foreach (var c in moved)
        {
            if (char.IsAsciiDigit(c)) digits.Append(c);
            else if (char.IsAsciiLetterUpper(c)) digits.Append((c - 'A' + 10).ToString(CultureInfo.InvariantCulture));
            else return false;
        }
        return BigInteger.Parse(digits.ToString(), CultureInfo.InvariantCulture) % 97 == 1;
    }

    /// <summary>13 to 19 digits with one kind of separator, a known issuer prefix and length, and a valid Luhn checksum.</summary>
    internal static bool IsCard(string value)
    {
        if (value.Contains(' ', StringComparison.Ordinal) && value.Contains('-', StringComparison.Ordinal)) return false;
        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length is < 13 or > 19 || !Luhn(digits)) return false;
        return IssuerAccepts(digits);
    }

    private static bool IssuerAccepts(string d)
    {
        int P(int n) => int.Parse(d.AsSpan(0, n), CultureInfo.InvariantCulture);
        var len = d.Length;
        if (d[0] == '4') return len is 13 or 16 or 19;                                         // Visa
        if (P(2) is >= 51 and <= 55 || P(4) is >= 2221 and <= 2720) return len == 16;           // Mastercard
        if (P(2) is 34 or 37) return len == 15;                                                 // American Express
        if (P(4) == 6011 || P(2) == 65 || P(3) is >= 644 and <= 649) return len is >= 16 and <= 19; // Discover
        if (P(4) is >= 3528 and <= 3589) return len is >= 16 and <= 19;                        // JCB
        if (P(3) is >= 300 and <= 305 || P(2) is 36 or 38 or 39) return len is >= 14 and <= 19; // Diners Club
        if (P(2) == 62) return len is >= 16 and <= 19;                                          // UnionPay
        return false;
    }

    internal static bool Luhn(string digits)
    {
        var sum = 0;
        for (int i = digits.Length - 1, k = 0; i >= 0; i--, k++)
        {
            var n = digits[i] - '0';
            if (k % 2 == 1) { n *= 2; if (n > 9) n -= 9; }
            sum += n;
        }
        return sum % 10 == 0;
    }

    internal static bool IsEmail(string value)
    {
        var at = value.IndexOf('@', StringComparison.Ordinal);
        var local = value[..at];
        return local.Length > 0 && local[0] != '.' && local[^1] != '.' && !local.Contains("..", StringComparison.Ordinal);
    }

    internal static bool IsIpv4(string value)
    {
        var parts = value.Split('.');
        foreach (var p in parts)
            if ((p.Length > 1 && p[0] == '0') || !int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > 255) return false;
        return true;
    }

    internal static bool IsIpv6(string value)
    {
        if (!value.Any(char.IsAsciiHexDigit)) return false;
        var colons = value.Count(c => c == ':');
        if (!value.Contains("::", StringComparison.Ordinal) && colons != 7) return false;
        return IPAddress.TryParse(value, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
    }

    /// <summary>
    /// The length of the longest valid phone number at the start of a candidate: international (a + and 8 to 15 digits),
    /// national with a trunk 0 (10 or 11 digits), or the North American form. Groups at the end are dropped one by one, so
    /// a number followed by another figure is still found.
    /// </summary>
    internal static int? LongestPhone(string candidate)
    {
        var ends = new List<int>();
        for (var i = 0; i < candidate.Length; i++)
            if (char.IsAsciiDigit(candidate[i]) && (i + 1 == candidate.Length || !char.IsAsciiDigit(candidate[i + 1]))) ends.Add(i + 1);
        for (var e = ends.Count - 1; e >= 0; e--)
        {
            var value = candidate[..ends[e]];
            if (IsPhone(value)) return value.Length;
        }
        return null;
    }

    internal static bool IsPhone(string value)
    {
        if (DateLike.IsMatch(value)) return false;
        if (value.Count(c => c == '(') != value.Count(c => c == ')')) return false;
        for (var i = 1; i < value.Length; i++)
            if (!char.IsAsciiDigit(value[i]) && !char.IsAsciiDigit(value[i - 1]) && !(value[i - 1] == ')' && value[i] == ' ') && !(value[i - 1] == ' ' && value[i] == '('))
                return false; // two separators in a row
        var digits = value.Count(char.IsAsciiDigit);
        if (value[0] == '+') return digits is >= 8 and <= 15;
        var first = value.TrimStart('(');
        if (first.Length > 0 && first[0] == '0') return digits is 10 or 11;
        return UsPhone.IsMatch(value);
    }
}
