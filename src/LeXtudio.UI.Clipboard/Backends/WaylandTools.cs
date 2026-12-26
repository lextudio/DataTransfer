using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace LeXtudio.UI.Hosting;

/// <summary>
/// The programs of the wl-clipboard package. Wayland gives the clipboard only to the window the user works with; they have a way around
/// that. They carry text here.
/// </summary>
internal static class WaylandTools
{
    internal static TextClipboard Clipboard { get; } = new(
        ReadText,
        static text =>
        {
            if (!(text.Length == 0 ? CommandLineTool.TryRead("wl-copy", "--clear", out _) : CommandLineTool.TryWrite("wl-copy", "", text)))
            {
                throw new InvalidOperationException("wl-copy is missing or did not take the text.");
            }
        },
        static exception => exception is InvalidOperationException);

    // Asked for just "text", wl-paste also gives a list of files or a page's source.
    private static readonly string[] s_types = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING", "TEXT"];

    /// <returns>Null when the clipboard has no text. That is an answer: nobody else has to be asked.</returns>
    private static string? ReadText()
    {
        // It also fails when nothing is copied, but then it ran.
        CommandLineTool.TryRead("wl-paste", "--list-types", out string? types);
        string[] offered = (types ?? throw new InvalidOperationException("wl-paste is missing or does not answer.")).Split('\n');
        return Array.Find(s_types, offered.Contains) is not { } type ? null
            : CommandLineTool.TryRead("wl-paste", $"--no-newline --type {type}", out string? text) ? text
            : throw new InvalidOperationException("wl-paste did not give the text.");
    }
}

/// <summary>Programs that copy and paste. The ones that copy leave a process behind that serves the text.</summary>
internal static class CommandLineTool
{
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(2);

    internal static bool TryWrite(string tool, string arguments, string text) => TryRun(tool, arguments, text, out _);

    /// <summary>Also gives what a program wrote that failed. Null: it did not run to its end.</summary>
    internal static bool TryRead(string tool, string arguments, out string? text) => TryRun(tool, arguments, null, out text);

    private static bool TryRun(string tool, string arguments, string? input, out string? output)
    {
        output = null;
        try
        {
            // What stays behind would keep an output of this process open that someone reads.
            using Process? process = Process.Start(new ProcessStartInfo(tool, arguments)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = Encoding.UTF8,
            });
            if (process is null)
            {
                return false;
            }

            // Only a program that reads ends its output when it ends.
            Task<string>? reading = input is null ? process.StandardOutput.ReadToEndAsync() : null;
            if (input is not null)
            {
                process.StandardInput.Write(input);
            }

            process.StandardInput.Close();
            if (!process.WaitForExit(s_patience))
            {
                process.Kill();
                return false;
            }

            output = reading is not null && reading.Wait(s_patience) ? reading.Result : null;
            return process.ExitCode == 0;
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }
}
