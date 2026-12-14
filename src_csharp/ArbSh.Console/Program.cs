using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ArbSh.Core;
using ArbSh.Core.Hosting;
using ArbSh.Console.I18n;

namespace ArbSh.Console
{
    internal static class Program
    {
        private const string ExitCommand = "اخرج";
        private const string Prompt = "أربش> ";
        private const string ContinuationPrompt = ">> ";
        private static CancellationTokenSource? s_runningCommand;
        private static readonly ManualResetEventSlim s_idle = new(initialState: true);

        private static int Main(string[] args)
        {
            if (!HostCommandLine.TryParse(args, out HostCommandLine commandLine, out string? parseError))
            {
                using var usageError = OpenStandardWriter(System.Console.OpenStandardError());
                usageError.Write($"{parseError}\n{HostCommandLine.Usage}");
                return HostExitCodes.Usage;
            }

            if (commandLine.Mode != HostMode.Interactive)
            {
                return RunNonInteractive(commandLine);
            }

            if (ConsoleEnvironment.TryLaunchInBetterTerminal(args))
            {
                return HostExitCodes.Success;
            }

            System.Console.InputEncoding = Encoding.UTF8;
            System.Console.OutputEncoding = Encoding.UTF8;
            WindowsConsoleApi.EnableVirtualTerminalOutput();

            var sink = new ConsoleExecutionSink();
            var session = new ShellSessionState(ResolveInitialWorkingDirectory(commandLine.WorkingDirectory, sink));
            var executionOptions = new ExecutionOptions
            {
                EmitDebug = commandLine.DebugConsole
            };

            ConsoleRTLDisplay.DisplayRTLText("مرحباً بكم في أربش (النموذج الأولي)!", rightAlign: true);
            ConsoleRTLDisplay.DisplayRTLText("اكتب 'اخرج' للخروج.", rightAlign: true);
            System.Console.WriteLine();

            if (executionOptions.EmitDebug)
            {
                ConsoleEnvironment.DisplayConsoleInfo();
                System.Console.WriteLine(ArabicConsoleInput.GetInputInfo());
                System.Console.WriteLine();
            }
            else
            {
                var consoleInfo = ConsoleEnvironment.DetectConsoleEnvironment();
                if (consoleInfo.ArabicSupport == ConsoleEnvironment.ArabicSupportLevel.Poor
                    && !System.Console.IsOutputRedirected)
                {
                    ConsoleRTLDisplay.DisplayRTLText("⚠️  تحذير: المحطة الحالية لا تدعم النص العربي بشكل جيد", rightAlign: true);
                    ConsoleRTLDisplay.DisplayRTLText("💡 نصيحة: استخدم Windows Terminal للحصول على أفضل عرض للنص العربي", rightAlign: true);
                    System.Console.WriteLine();
                }
            }

            ArabicConsoleInput.Initialize(ArabicConsoleInput.InputStrategy.Auto);

            // Ctrl+C cancels the running command and keeps the shell; at the prompt the line editor reads it
            // as a key and clears the line. On a terminal it never ends the shell (اخرج or Ctrl+D do); with
            // redirected input it still ends an idle shell as before.
            System.Console.CancelKeyPress += (_, e) =>
            {
                if (Volatile.Read(ref s_runningCommand) is { } running)
                {
                    e.Cancel = true;
                    running.Cancel();
                }
                else if (!System.Console.IsInputRedirected)
                {
                    e.Cancel = true;
                }
            };

            // A host stopping arbsh (Qalam's stop button sends SIGTERM) must not leave the
            // command's process tree or background jobs behind, so end them before the runtime exits.
            using PosixSignalRegistration terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ =>
            {
                Volatile.Read(ref s_runningCommand)?.Cancel();
                s_idle.Wait(TimeSpan.FromSeconds(5));
                session.Jobs.StopAll(TimeSpan.FromSeconds(5));
            });

            var history = new CommandHistory(CommandHistory.DefaultFilePath);
            var editor = new ConsoleLineEditor(history, (text, caret) => TabCompletion.Complete(text, caret, session.CurrentDirectory));
            string? pendingInput = null;

            try
            {
                while (true)
                {
                    string? inputLine;

                    if (!System.Console.IsInputRedirected)
                    {
                        // Read RTL interactively while preserving logical order for parser/executor.
                        inputLine = editor.ReadLine(pendingInput is null ? Prompt : ContinuationPrompt, out bool interrupted);
                        if (interrupted)
                        {
                            pendingInput = null;
                            continue;
                        }

                        if (inputLine is not null)
                        {
                            // اقتباس أو قوس مفتوح أو «|» في آخر السطر: ينتظر الأمر سطرًا آخر.
                            string fullInput = pendingInput is null ? inputLine : pendingInput + "\n" + inputLine;
                            pendingInput = Parser.IsIncomplete(fullInput) ? fullInput : null;
                            if (pendingInput is not null)
                            {
                                continue;
                            }

                            inputLine = fullInput;
                            history.Add(Parser.ToSingleLine(inputLine.Trim()));
                        }
                    }
                    else
                    {
                        inputLine = ArabicConsoleInput.ReadLine();
                    }

                    if (inputLine is null)
                    {
                        break;
                    }

                    inputLine = inputLine.Trim();
                    if (string.IsNullOrWhiteSpace(inputLine))
                    {
                        continue;
                    }

                    if (string.Equals(inputLine, ExitCommand, StringComparison.Ordinal))
                    {
                        break;
                    }

                    var cancellation = new CancellationTokenSource();
                    s_idle.Reset();
                    Volatile.Write(ref s_runningCommand, cancellation);
                    try
                    {
                        ShellEngine.ExecuteInput(
                            inputLine, sink, executionOptions, session, cancellationToken: cancellation.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // The executor already reported the cancellation and its exit code.
                    }
                    catch (NotImplementedException ex)
                    {
                        sink.WriteWarning($"Feature not implemented: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        sink.WriteError($"ERROR: {ex.Message}");
                    }
                    finally
                    {
                        Volatile.Write(ref s_runningCommand, null);
                        s_idle.Set();
                    }
                }
            }
            catch (Exception ex)
            {
                sink.WriteError($"FATAL ERROR: {ex.Message}");
            }
            finally
            {
                session.Jobs.StopAll(TimeSpan.FromSeconds(5));
                ArabicConsoleInput.Cleanup();
                if (!System.Console.IsInputRedirected)
                {
                    System.Console.WriteLine("تم إغلاق أربش.");
                }
            }

            return session.LastExitCode;
        }

        private static int RunNonInteractive(HostCommandLine commandLine)
        {
            // نص منطقي بلا BOM: الخرج موجه للبرامج لا للعرض البصري.
            using var output = OpenStandardWriter(System.Console.OpenStandardOutput());
            using var error = OpenStandardWriter(System.Console.OpenStandardError());
            using var cancellation = new CancellationTokenSource();
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
            using var quit = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, Cancel);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);

            return CommandModeHost.Run(commandLine, output, error, cancellationToken: cancellation.Token);

            void Cancel(PosixSignalContext context)
            {
                context.Cancel = true;
                cancellation.Cancel();
            }
        }

        private static StreamWriter OpenStandardWriter(Stream stream) =>
            new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };

        private static string? ResolveInitialWorkingDirectory(string? requestedPath, ConsoleExecutionSink sink)
        {
            if (string.IsNullOrWhiteSpace(requestedPath))
            {
                return null;
            }

            try
            {
                string fullPath = System.IO.Path.GetFullPath(requestedPath);
                if (System.IO.Directory.Exists(fullPath))
                {
                    return fullPath;
                }

                sink.WriteWarning($"تحذير: المجلد الابتدائي غير موجود: {requestedPath}");
                return null;
            }
            catch (Exception ex)
            {
                sink.WriteWarning($"تحذير: تعذّر استخدام المجلد الابتدائي '{requestedPath}': {ex.Message}");
                return null;
            }
        }
    }
}
