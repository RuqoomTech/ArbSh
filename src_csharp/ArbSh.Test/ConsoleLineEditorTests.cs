using ArbSh.Console.I18n;
using ArbSh.Core.Hosting;
using Xunit;

namespace ArbSh.Test;

public class ConsoleLineEditorTests
{
    private static ConsoleKeyInfo Key(ConsoleKey key, char ch = '\0', bool control = false) =>
        new(ch, key, shift: false, alt: false, control: control);

    private static ConsoleLineEditor Type(string text, CommandHistory? history = null, Func<string, int, CompletionResult>? complete = null)
    {
        var editor = new ConsoleLineEditor(history ?? new CommandHistory(), complete ?? ((t, c) => new CompletionResult(t, c, [])));
        foreach (char ch in text)
        {
            editor.Apply(Key(ConsoleKey.NoName, ch), out _);
        }

        return editor;
    }

    [Fact]
    public void UpAndDownWalkHistoryAndRestoreTheDraft()
    {
        var history = new CommandHistory();
        history.Add("اطبع 1");
        history.Add("اطبع 2");
        ConsoleLineEditor editor = Type("مسو", history);

        editor.Apply(Key(ConsoleKey.UpArrow), out _);
        Assert.Equal("اطبع 2", editor.Text);
        editor.Apply(Key(ConsoleKey.UpArrow), out _);
        Assert.Equal("اطبع 1", editor.Text);
        editor.Apply(Key(ConsoleKey.DownArrow), out _);
        editor.Apply(Key(ConsoleKey.DownArrow), out _);
        Assert.Equal("مسو", editor.Text);
    }

    [Fact]
    public void TabCompletesAndReportsCandidatesOnlyWhenNothingWasAdded()
    {
        ConsoleLineEditor editor = Type("اط", complete: (t, c) => new CompletionResult("اطبع ", 5, []));
        editor.Apply(Key(ConsoleKey.Tab, '\t'), out IReadOnlyList<string>? candidates);
        Assert.Equal("اطبع ", editor.Text);
        Assert.Equal(5, editor.Caret);
        Assert.Null(candidates);

        editor = Type("م", complete: (t, c) => new CompletionResult(t, c, ["مساعدة", "مسار"]));
        editor.Apply(Key(ConsoleKey.Tab, '\t'), out candidates);
        Assert.Equal(["مساعدة", "مسار"], candidates);
    }

    [Fact]
    public void ControlCClearsTheLineInsteadOfEndingTheShell()
    {
        ConsoleLineEditor editor = Type("اطبع");
        Assert.Equal(ConsoleLineEditor.KeyResult.Interrupt, editor.Apply(Key(ConsoleKey.C, '\u0003', control: true), out _));
        Assert.Equal(string.Empty, editor.Text);
        Assert.Equal(ConsoleLineEditor.KeyResult.EndOfInput, editor.Apply(Key(ConsoleKey.D, '\u0004', control: true), out _));
    }

    [Fact]
    public void ADeleteByteFromAVtTerminalErasesLikeBackspace()
    {
        ConsoleLineEditor editor = Type("ابت");
        editor.Apply(new ConsoleKeyInfo('\u007f', 0, shift: false, alt: false, control: false), out _);
        Assert.Equal("اب", editor.Text);
    }

    [Fact]
    public void ArrowsMoveTheCaretTheWayTheLineReadsFromTheRight()
    {
        ConsoleLineEditor editor = Type("ابت");
        editor.Apply(Key(ConsoleKey.RightArrow), out _);
        Assert.Equal(2, editor.Caret);
        editor.Apply(Key(ConsoleKey.LeftArrow), out _);
        Assert.Equal(3, editor.Caret);
    }

    [Fact]
    public void LayoutPinsTheLineToTheRightEdgeWithTheCursorAfterTheLastLetter()
    {
        (string visual, int start, int cursor) = ConsoleLineEditor.Layout("أ> ", "ب", 1, 20);
        Assert.Equal(19, start + visual.Length);
        Assert.Equal(start - 1, cursor);

        (_, _, int atStart) = ConsoleLineEditor.Layout("أ> ", "ب", 0, 20);
        Assert.Equal(start, atStart);
    }

    [Fact]
    public void LayoutKeepsTheEndOfALongLineVisible()
    {
        (string visual, int start, _) = ConsoleLineEditor.Layout("أ> ", new string('ب', 50), 50, 20);
        Assert.Equal(19, visual.Length);
        Assert.Equal(0, start);
    }

    [Fact]
    public void MultilineTextKeepsItsLineOrderOnATerminal()
    {
        string[] lines = ConsoleRTLDisplay.ProcessTextForRTLDisplay("سطر أول\r\nوسطر ثان").Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal(ConsoleRTLDisplay.ProcessTextForRTLDisplay("سطر أول"), lines[0]);
        Assert.Equal(ConsoleRTLDisplay.ProcessTextForRTLDisplay("وسطر ثان"), lines[1]);
    }

    [Fact]
    public void AMarkDoesNotBreakTheJoinBetweenTwoLetters()
    {
        // «يُن»: الياء أولية والنون وسطية رغم الضمة بينهما.
        Assert.Equal("\uFEF3\u064F\uFEE8", ArbSh.Core.I18n.ArabicShaper.Shape("\u064A\u064F\u0646\u0641").Substring(0, 3));
    }

    [Fact]
    public void ReorderedArabicKeepsEachMarkAfterItsLetter()
    {
        // «ًا» بعد العكس: الحركة قبل الألف، فتعود بعده.
        Assert.Equal("\uFE8E\u064B\uFE92", ConsoleRTLDisplay.MoveMarksAfterTheirLetters("\u064B\uFE8E\uFE92"));
        Assert.Equal("ab", ConsoleRTLDisplay.MoveMarksAfterTheirLetters("ab"));
        Assert.Equal("\u064B", ConsoleRTLDisplay.MoveMarksAfterTheirLetters("\u064B"));
    }

    [Fact]
    public void AHostThatSetsTermIsTrustedSoArbShDoesNotRelaunchItself()
    {
        string? term = Environment.GetEnvironmentVariable("TERM");
        string? session = Environment.GetEnvironmentVariable("WT_SESSION");
        try
        {
            Environment.SetEnvironmentVariable("WT_SESSION", null);
            Environment.SetEnvironmentVariable("TERM", "xterm-256color");
            Assert.Equal(ConsoleEnvironment.ArabicSupportLevel.Good, ConsoleEnvironment.DetectConsoleEnvironment().ArabicSupport);
            Environment.SetEnvironmentVariable("TERM", "dumb");
            Assert.NotEqual(ConsoleEnvironment.ArabicSupportLevel.Good, ConsoleEnvironment.DetectConsoleEnvironment().ArabicSupport);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TERM", term);
            Environment.SetEnvironmentVariable("WT_SESSION", session);
        }
    }
}
