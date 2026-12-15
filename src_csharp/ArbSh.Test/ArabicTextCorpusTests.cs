using System.Globalization;
using System.Text.Json;
using ArbSh.Console.I18n;
using ArbSh.Core;
using ArbSh.Core.Hosting;
using ArbSh.Core.I18n;
using Xunit;

namespace ArbSh.Test;

/// <summary>
/// يشغّل ArbSh، المرجع والمالك، على مدونة eco-arabic-text-corpus-v1 كلها.
/// Runs ArbSh, the owner and reference implementation, over every case of eco-arabic-text-corpus-v1.
/// </summary>
public class ArabicTextCorpusTests
{
    private static readonly string CorpusDirectory = Path.Combine(AppContext.BaseDirectory, "corpus", "eco-arabic-text-corpus-v1");

    private static JsonElement Load(string category)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(CorpusDirectory, "manifest.json")));
        string file = manifest.RootElement.GetProperty("categories").GetProperty(category).GetString()!;
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(CorpusDirectory, file)));
        Assert.Equal(category, document.RootElement.GetProperty("category").GetString());
        return document.RootElement.GetProperty("cases").Clone();
    }

    public static TheoryData<string> Ids(string category)
    {
        var data = new TheoryData<string>();
        foreach (JsonElement c in Load(category).EnumerateArray())
        {
            data.Add(c.GetProperty("id").GetString()!);
        }

        return data;
    }

    private static JsonElement Case(string category, string id) =>
        Load(category).EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);

    private static string Text(JsonElement c, string name) => c.GetProperty(name).GetString()!;

    // The corpus counts code points; .NET strings count UTF-16 units.
    private static int ToUtf16(string text, int codePoints)
    {
        int index = 0;
        for (int i = 0; i < codePoints; i++)
        {
            index += char.IsSurrogatePair(text, index) ? 2 : 1;
        }

        return index;
    }

    private static int ToCodePoints(string text, int utf16) => text[..utf16].EnumerateRunes().Count();

    [Fact]
    public void EveryCategoryHasUniquePrefixedIds()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(CorpusDirectory, "manifest.json")));
        Assert.Equal("eco-arabic-text-corpus-v1", manifest.RootElement.GetProperty("id").GetString());
        Assert.Equal("unicode-code-points", manifest.RootElement.GetProperty("offsets").GetString());

        var seen = new HashSet<string>();
        foreach (JsonProperty category in manifest.RootElement.GetProperty("categories").EnumerateObject())
        {
            foreach (JsonElement c in Load(category.Name).EnumerateArray())
            {
                string id = c.GetProperty("id").GetString()!;
                Assert.StartsWith(category.Name + "-", id);
                Assert.True(seen.Add(id), $"duplicate corpus id {id}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Ids), "grapheme")]
    public void Grapheme(string id)
    {
        JsonElement c = Case("grapheme", id);
        string text = Text(c, "text");
        int[] starts = StringInfo.ParseCombiningCharacters(text);
        string[] clusters = starts.Select((start, i) => text[start..(i + 1 < starts.Length ? starts[i + 1] : text.Length)]).ToArray();

        Assert.Equal(c.GetProperty("clusters").EnumerateArray().Select(e => e.GetString()!), clusters);
    }

    private static TerminalInputBuffer Edit(JsonElement c)
    {
        string text = Text(c, "text");
        var buffer = new TerminalInputBuffer();
        buffer.InsertText(text);
        buffer.SetCaretFromLogicalIndex(ToUtf16(text, c.GetProperty("caret").GetInt32()));

        foreach (string op in c.GetProperty("ops").EnumerateArray().Select(e => e.GetString()!))
        {
            bool shift = op.StartsWith("shift+", StringComparison.Ordinal);
            switch (shift ? op["shift+".Length..] : op)
            {
                case "previous": buffer.MoveCaretLeft(shift); break;
                case "next": buffer.MoveCaretRight(shift); break;
                case "home": buffer.MoveCaretHome(shift); break;
                case "end": buffer.MoveCaretEnd(shift); break;
                case "backspace": buffer.Backspace(); break;
                case "delete": buffer.DeleteForward(); break;
                case "select-all": buffer.SelectAll(); break;
                case var insert when insert.StartsWith("insert:", StringComparison.Ordinal):
                    buffer.InsertText(insert["insert:".Length..]);
                    break;
                default: throw new InvalidOperationException($"unknown corpus op {op}");
            }
        }

        JsonElement expect = c.GetProperty("expect");
        Assert.Equal(Text(expect, "text"), buffer.Text);
        Assert.Equal(expect.GetProperty("caret").GetInt32(), ToCodePoints(buffer.Text, buffer.CaretIndex));
        return buffer;
    }

    [Theory]
    [MemberData(nameof(Ids), "cursor")]
    public void Cursor(string id) => Edit(Case("cursor", id));

    [Theory]
    [MemberData(nameof(Ids), "selection")]
    public void Selection(string id)
    {
        JsonElement c = Case("selection", id);
        TerminalInputBuffer buffer = Edit(c);
        JsonElement expect = c.GetProperty("expect");

        if (expect.GetProperty("selection").ValueKind == JsonValueKind.Null)
        {
            Assert.False(buffer.HasSelection);
        }
        else
        {
            int[] range = expect.GetProperty("selection").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            Assert.True(buffer.HasSelection);
            Assert.Equal(range[0], ToCodePoints(buffer.Text, buffer.Selection!.Value.Start));
            Assert.Equal(range[1], ToCodePoints(buffer.Text, buffer.Selection!.Value.End));
        }

        Assert.Equal(Text(expect, "selected"), buffer.GetSelectedText());
    }

    [Theory]
    [MemberData(nameof(Ids), "shaping")]
    public void Shaping(string id)
    {
        JsonElement c = Case("shaping", id);
        Assert.Equal(Text(c, "shaped"), ArabicShaper.Shape(Text(c, "text")));
    }

    [Theory]
    [MemberData(nameof(Ids), "bidi")]
    public void Bidi(string id)
    {
        JsonElement c = Case("bidi", id);
        int level = Text(c, "direction") switch { "ltr" => 0, "rtl" => 1, "auto" => -1, var d => throw new InvalidOperationException(d) };
        Assert.Equal(Text(c, "visual"), BidiAlgorithm.ProcessString(Text(c, "text"), level));
    }

    [Theory]
    [MemberData(nameof(Ids), "clipboard")]
    public void Clipboard(string id)
    {
        // ArbSh copies from its logical model; the row pins what it writes, so a host holding only rows can check its copy.
        JsonElement c = Case("clipboard", id);
        string row = Text(c, "row");
        Assert.Equal(row, ConsoleRTLDisplay.ProcessTextForRTLDisplay(Text(c, "logical")));

        // A row-only host may copy any equivalent, so each must be a text ArbSh really writes as this row.
        if (c.TryGetProperty("equivalent", out JsonElement equivalents))
        {
            foreach (JsonElement equivalent in equivalents.EnumerateArray())
            {
                Assert.NotEqual(Text(c, "logical"), equivalent.GetString());
                Assert.Equal(row, ConsoleRTLDisplay.ProcessTextForRTLDisplay(equivalent.GetString()!));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Ids), "wrapping")]
    public void Wrapping(string id)
    {
        JsonElement c = Case("wrapping", id);
        string text = Text(c, "text");
        int columns = c.GetProperty("columns").GetInt32();
        Assert.Equal(c.GetProperty("lines").EnumerateArray().Select(l => l.GetString()), ConsoleRTLDisplay.WrapLogicalLines(text, columns));
        Assert.Equal(c.GetProperty("rows").EnumerateArray().Select(r => r.GetString()), ConsoleRTLDisplay.WrapForRTLDisplay(text, columns));
    }

    [Theory]
    [MemberData(nameof(Ids), "path")]
    public void PathCase(string id)
    {
        JsonElement c = Case("path", id);
        string path = Text(c, "path");
        Assert.Equal(Text(c, "row"), ConsoleRTLDisplay.ProcessPathForRTLDisplay(path));

        // The shell hands the file system the path it was given (single quotes take no escapes).
        ParsedCommand command = Parser.Parse($"ls '{path}'").Single().Single();
        Assert.Equal(path, Assert.Single(command.InvocationArguments));
    }
}
