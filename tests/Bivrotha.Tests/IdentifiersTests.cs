using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Bivrotha;
using Xunit;

// The shared identifier vectors (sdk/conformance.d/dx-sdk-helpers.json) against Identifiers.
public class IdentifiersTests
{
    static string FixturePath([System.Runtime.CompilerServices.CallerFilePath] string here = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../.."));
        var mirror = Path.Combine(root, "testdata/conformance.json");
        return File.Exists(mirror) ? mirror : Path.Combine(root, "../conformance.json");
    }

    static readonly JsonElement Cases = JsonDocument.Parse(File.ReadAllText(FixturePath())).RootElement.GetProperty("identifierHelpers").GetProperty("cases");

    public static IEnumerable<object[]> Names() => Cases.EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    static object? Plain(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => e.EnumerateArray().Select(Plain).ToList(),
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => Plain(p.Value)),
        _ => null,
    };

    [Theory, MemberData(nameof(Names))]
    public void Conformance(string name)
    {
        var c = Cases.EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        List<string>? List(string k) => c.TryGetProperty(k, out var v) ? v.EnumerateArray().Select(x => x.GetString()!).ToList() : null;
        string? Opt(string k) => c.TryGetProperty(k, out var v) ? v.GetString() : null;
        var input = c.GetProperty("input");
        var expect = Plain(c.GetProperty("expect"));
        object? got = c.GetProperty("fn").GetString() switch
        {
            "normalizeEmail" => Identifiers.NormalizeEmail(input.GetString()!),
            "normalizePhone" => Identifiers.NormalizePhone(input.GetString()!, Opt("defaultCallingCode")),
            "hashIdentifier" => Identifiers.HashIdentifier(Opt("kind")!, input.GetString()!, Opt("defaultCallingCode")),
            _ => Identifiers.ScrubPii(Plain(input), List("allow"), List("deny")),
        };
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expect), System.Text.Json.JsonSerializer.Serialize(got));
    }
}
