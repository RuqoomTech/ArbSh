using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using ArbSh.Core.Hosting;

namespace ArbSh.Console.I18n
{
    /// <summary>
    /// محرر سطر الطرفية: يكتب الأمر منطقيًا ويعرضه مشكّلًا ومرتبًا من اليمين، مع السجل بالسهمين
    /// والإكمال بـTab وإلغاء السطر بـCtrl+C. يرسم بتسلسلات VT فيعمل في Windows Terminal ولوحة قلم وطرفيات لينكس.
    /// </summary>
    public sealed class ConsoleLineEditor
    {
        public enum KeyResult { Continue, Submit, Interrupt, EndOfInput }

        private readonly TerminalInputBuffer _buffer = new();
        private readonly CommandHistory _history;
        private readonly Func<string, int, CompletionResult> _complete;

        public ConsoleLineEditor(CommandHistory history, Func<string, int, CompletionResult> complete)
        {
            _history = history;
            _complete = complete;
        }

        public string Text => _buffer.Text;

        public int Caret => _buffer.CaretIndex;

        /// <summary>
        /// يطبق مفتاحًا واحدًا على السطر. يُرجع المرشحين في <paramref name="candidates"/> حين يتعدد الإكمال
        /// ولا يبقى جزء مشترك يُكمل، ليعرضهم المستدعي.
        /// </summary>
        public KeyResult Apply(ConsoleKeyInfo key, out IReadOnlyList<string>? candidates)
        {
            candidates = null;
            bool control = (key.Modifiers & ConsoleModifiers.Control) != 0;

            if (control && key.Key == ConsoleKey.C)
            {
                _buffer.Clear();
                return KeyResult.Interrupt;
            }

            if (control && key.Key == ConsoleKey.D && _buffer.Text.Length == 0)
            {
                return KeyResult.EndOfInput;
            }

            // طرفيات VT ترسل Backspace بايت DEL (0x7f) فقد يصل محرفًا بلا مفتاح معروف.
            ConsoleKey pressed = key.KeyChar is '\b' or '\u007f' ? ConsoleKey.Backspace : key.Key;
            switch (pressed)
            {
                case ConsoleKey.Enter:
                    return KeyResult.Submit;
                case ConsoleKey.Backspace:
                    _buffer.Backspace();
                    break;
                case ConsoleKey.Delete:
                    _buffer.DeleteForward();
                    break;
                // السطر يُقرأ من اليمين: السهم الأيسر يتقدم منطقيًا والأيمن يرجع.
                case ConsoleKey.LeftArrow:
                    _buffer.MoveCaretRight(extendSelection: false);
                    break;
                case ConsoleKey.RightArrow:
                    _buffer.MoveCaretLeft(extendSelection: false);
                    break;
                case ConsoleKey.Home:
                    _buffer.MoveCaretHome(extendSelection: false);
                    break;
                case ConsoleKey.End:
                    _buffer.MoveCaretEnd(extendSelection: false);
                    break;
                case ConsoleKey.UpArrow:
                case ConsoleKey.DownArrow:
                    string? recalled = key.Key == ConsoleKey.UpArrow ? _history.Previous(_buffer.Text) : _history.Next();
                    if (recalled is not null)
                    {
                        _buffer.Clear();
                        _buffer.InsertText(recalled);
                    }

                    break;
                case ConsoleKey.Tab:
                    CompletionResult completion = _complete(_buffer.Text, _buffer.CaretIndex);
                    if (completion.Candidates.Count > 0 && completion.Text == _buffer.Text)
                    {
                        candidates = completion.Candidates;
                    }

                    _buffer.Clear();
                    _buffer.InsertText(completion.Text);
                    _buffer.SetCaretFromLogicalIndex(completion.Caret);
                    break;
                case ConsoleKey.Escape:
                    _buffer.Clear();
                    break;
                default:
                    if (!control && !char.IsControl(key.KeyChar))
                    {
                        _buffer.InsertText(key.KeyChar.ToString());
                    }

                    break;
            }

            return KeyResult.Continue;
        }

        /// <summary>
        /// يحسب السطر المرئي: الموجه والنص مشكّلين ومرتبين، ملاصقين للحافة اليمنى مع ترك العمود الأخير
        /// فارغًا كي لا تلتف الطرفية. يُرجع عمود البداية وعمود المؤشر (من الصفر).
        /// </summary>
        public static (string Visual, int Start, int Cursor) Layout(string prompt, string text, int caret, int width)
        {
            int usable = Math.Max(1, width - 1);
            string visual = ConsoleRTLDisplay.ProcessTextForRTLDisplay(prompt + text);
            // shortcut: the caret is placed as if the line were all right-to-left, so inside a Latin word it sits at the mirrored spot; map through the BiDi levels if that bothers users.
            int beforeCaret = ConsoleRTLDisplay.ProcessTextForRTLDisplay(prompt + text[..caret]).Length;
            int afterCaret = visual.Length - beforeCaret;

            // سطر أطول من العرض يُقص من اليمين فيبقى آخر المكتوب ظاهرًا عند المؤشر.
            if (visual.Length > usable)
            {
                visual = visual[..usable];
            }

            int start = usable - visual.Length;
            // المؤشر على الخانة يسار الحد المنطقي، حيث يظهر الحرف التالي في سطر من اليمين.
            int cursor = Math.Clamp(start + afterCaret - 1, 0, usable);
            return (visual, start, cursor);
        }

        /// <summary>
        /// يقرأ سطرًا من الطرفية. null عند نهاية الإدخال (Ctrl+D على سطر فارغ)، و<paramref name="interrupted"/>
        /// صحيح إذا ألغى Ctrl+C السطر.
        /// </summary>
        public string? ReadLine(string prompt, out bool interrupted)
        {
            interrupted = false;
            _buffer.Clear();
            bool treatControlC = System.Console.TreatControlCAsInput;
            System.Console.TreatControlCAsInput = true;
            try
            {
                int width = Width();
                Redraw(prompt, width);
                while (true)
                {
                    // الطرفية لا ترسل مفتاحًا عند تغيير حجمها، فيُعاد الرسم حين يتغير العرض أثناء الانتظار.
                    while (!System.Console.KeyAvailable)
                    {
                        Thread.Sleep(30);
                        if (Width() != width)
                        {
                            width = Width();
                            Redraw(prompt, width);
                        }
                    }

                    string before = _buffer.Text;
                    KeyResult result = Apply(System.Console.ReadKey(intercept: true), out IReadOnlyList<string>? candidates);
                    switch (result)
                    {
                        case KeyResult.Submit:
                            Write("\r\n");
                            return _buffer.Text;
                        case KeyResult.EndOfInput:
                            Write("\r\n");
                            return null;
                        case KeyResult.Interrupt:
                            // «^C» يُكتب يسار السطر الملغى لا فوق آخر حروفه.
                            (_, int start, _) = Layout(prompt, before, before.Length, width);
                            Write(start >= 2 ? $"\u001b[{start - 1}G^C\r\n" : "\r\n");
                            interrupted = true;
                            return string.Empty;
                    }

                    if (candidates is not null)
                    {
                        Write("\r\n");
                        ConsoleRTLDisplay.DisplayRTLText(string.Join("    ", candidates), rightAlign: true);
                    }

                    width = Width();
                    Redraw(prompt, width);
                }
            }
            finally
            {
                System.Console.TreatControlCAsInput = treatControlC;
            }
        }

        private void Redraw(string prompt, int width)
        {
            (string visual, int start, int cursor) = Layout(prompt, _buffer.Text, _buffer.CaretIndex, width);
            // يمسح السطر ثم يقفز إلى عمود البداية بدل الحشو بفراغات، فلا تلتف بقايا الحشو حين يضيق العرض.
            var line = new StringBuilder("\r\u001b[2K");
            line.Append($"\u001b[{start + 1}G").Append(visual).Append($"\u001b[{cursor + 1}G");
            Write(line.ToString());
        }

        private static void Write(string text)
        {
            System.Console.Out.Write(text);
            System.Console.Out.Flush();
        }

        private static int Width()
        {
            try
            {
                return System.Console.WindowWidth;
            }
            catch (System.IO.IOException)
            {
                return 80;
            }
        }
    }
}
