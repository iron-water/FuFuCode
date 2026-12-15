using FuFuCode.Core.Backend;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class TeamOutputTests
{
    public static void Run()
    {
        var checks = new Checks();
        const MemberSchemaMode strict = MemberSchemaMode.Strict, permissive = MemberSchemaMode.Permissive;
        const string prompt = "审查候选项\n\n给结论";
        TeamOutput.ValidateSchema(null);
        TeamOutput.ValidateSchema("  ");
        checks.Check(TeamOutput.Prompt(prompt, null) == prompt && TeamOutput.Prompt(prompt, " ") == prompt &&
                     TeamOutput.Validate("plain text", null, strict) is null && TeamOutput.Validate(null, "  ", strict) is null,
            "unstructured members have neither a format prompt nor an output restriction");

        // Existing Markdown template: outputSchema: {"type":"object","required":["answer"]}
        const string schema = """{"type":"object","required":["answer"]}""";
        const string result = """{"answer":"ok"}""";
        TeamOutput.ValidateSchema(schema);
        var formatted = TeamOutput.Prompt(prompt, schema);
        checks.Check(formatted.StartsWith(prompt, StringComparison.Ordinal) && formatted.Contains("纯 JSON") &&
                     formatted.EndsWith(schema, StringComparison.Ordinal), "append exact schema after the assignment");
        checks.Check(TeamOutput.Validate(result, schema, strict) is null && TeamOutput.Validate(result, schema, permissive) is null,
            "both modes accept the original structured member result");
        foreach (var mode in new[] { strict, permissive })
        {
            checks.Check(TeamOutput.Validate("not json", schema, mode)?.Contains("JSON") == true &&
                         TeamOutput.Validate(null, schema, mode)?.Contains("JSON") == true &&
                         TeamOutput.Validate("{\"Answer\":1}", schema, mode)?.Contains("answer") == true,
                $"{mode} reports a concrete diagnostic to the caller for failure or warning");
        }
        var fenced = $"```json\r\n{result}\r\n```";
        checks.Check(TeamOutput.Validate(fenced, schema, permissive) is null && TeamOutput.Validate(fenced, schema, strict) != null &&
                     TeamOutput.Validate("prefix " + result, schema, strict) != null && TeamOutput.Validate(result + result, schema, strict) != null,
            "only permissive accepts a complete JSON fence, strict requires one entire JSON value");
        checks.Check(TeamOutput.Validate("[]", """{"required":["answer"]}""", strict) != null &&
                     TeamOutput.Validate("""{"answer":1,"answer":2}""", schema, strict) != null,
            "non-objects and duplicate keys cannot satisfy a required-field template");

        const string nested = """
            {"type":"object","additionalProperties":false,"required":["findings"],"properties":{
              "findings":{"type":"array","items":{"type":"object","required":["line"],"properties":{
                "line":{"type":"integer"},"status":{"enum":["ok","review"]},"verified":{"type":"boolean"}}}},
              "summary":{"type":"string","description":"报告"},"version":{"const":1}}}
            """;
        TeamOutput.ValidateSchema(nested);
        string? Check(string text) => TeamOutput.Validate(text, nested, strict);
        checks.Check(Check("""{"findings":[{"line":5,"verified":false,"status":"ok"}],"summary":"通过","version":1}""") is null,
            "typed findings and optional fields validate recursively");
        checks.Check(Check("""{"findings":[{"line":1},{"line":1.5}]}""")?.Contains("$.findings[1].line") == true &&
                     Check("""{"findings":[{"line":1,"status":"other"}]}""")?.Contains("$.findings[0].status") == true &&
                     Check("""{"findings":[],"version":2}""")?.Contains("$.version") == true &&
                     Check("""{"findings":[],"unknown":0}""")?.Contains("unknown") == true,
            "diagnostics identify nested type, enum, constant and undeclared field violations");
        checks.Check(TeamOutput.Validate("[1.5,2]", """{"type":"array","items":{"type":"number"}}""", strict) is null &&
                     TeamOutput.Validate("{\"a\":1}", """{"additionalProperties":{"type":"string"}}""", strict)?.Contains("$.a") == true,
            "array results and schemas for extra fields apply their item constraints");
        const string integer = """{"type":"integer"}""";
        checks.Check(TeamOutput.Validate("5.0", integer, strict) is null && TeamOutput.Validate("123e70", integer, strict) is null &&
                     TeamOutput.Validate("120e-1", integer, strict) is null && TeamOutput.Validate("1e-40", integer, strict) != null,
            "integer validation checks the actual JSON value without narrowing or rounding");

        foreach (var invalid in new[]
        {
            "{", "[]", """{"type":"uuid"}""", """{"type":"object","type":"string"}""",
            """{"required":"answer"}""", """{"required":[1]}""", """{"required":["a","a"]}""",
            """{"properties":[]}""", """{"properties":{"answer":{"items":false}}}""",
            """{"enum":[]}""", """{"additionalProperties":0}""", """{"$ref":"missing"}""",
        })
            checks.Throws<ArgumentException>(() => TeamOutput.ValidateSchema(invalid), $"reject malformed or unsupported outputSchema: {invalid}");
    }
}
