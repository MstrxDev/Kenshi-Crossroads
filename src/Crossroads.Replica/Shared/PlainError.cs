// Kenshi: Crossroads C11 assignment 6: what a failure means, in plain words, for the player. GPL-3.0-or-later.
// A player-facing message never shows an exception's type, a parser's position or a stack frame: it says what happened and, where it can, what
// to do. The technical text still goes to the session's records (client.jsonl, the host's .err), where a problem report finds it.
using System.Net.Sockets;
using System.Text.Json;

namespace Crossroads.Play;

public static class PlainError
{
    /// <summary>An exception in plain words (no type name, no path, no parser position).</summary>
    public static string Of(Exception e) => e switch
    {
        JsonException => "the file is damaged or was edited",
        InvalidDataException => "the file is damaged",
        FileNotFoundException f => "a file is missing" + (f.FileName is { Length: > 0 } n ? $" ({Path.GetFileName(n)})" : ""),
        DirectoryNotFoundException => "a folder is missing",
        UnauthorizedAccessException => "Windows did not allow Crossroads to read or write a file there (permissions)",
        PathTooLongException => "a file path is too long for Windows: move the kit to a short folder such as C:\\Games\\Crossroads",
        SocketException => "the network connection failed",
        IOException io when io.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) => "a file is in use by another program",
        IOException io when io.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) => "the disk is full",
        IOException => "a file could not be read or written",
        System.ComponentModel.Win32Exception w when w.NativeErrorCode == 1260 || w.Message.Contains("Application Control", StringComparison.OrdinalIgnoreCase)
            => "Windows blocked the program from starting (Smart App Control or another application control policy)",
        System.ComponentModel.Win32Exception w when w.NativeErrorCode is 2 or 3 => "the program to start was not found",
        System.ComponentModel.Win32Exception => "Windows could not start the program",
        _ => "an unexpected error (the details are in this session's records; a problem report includes them)",
    };

    /// <summary>
    /// The first line of a host's error output in plain words: its own refusals (rollback protection, a second host, a port in use) say what to
    /// do; an exception becomes what it means. Null when nothing useful is there.
    /// </summary>
    public static string? OfHostError(string line)
    {
        string t = line.Trim();
        if (t.Length == 0) return null;
        int colon = t.IndexOf(": ", StringComparison.Ordinal);
        string type = colon > 0 && !t[..colon].Contains(' ') && t[..colon].Contains('.') ? t[..colon] : "";
        string message = type.Length > 0 ? t[(colon + 2)..] : t;
        if (message.StartsWith("Lineage: ", StringComparison.Ordinal))
            return "the world's checkpoint is older than its witness or does not match it (rollback protection), so the host refused to load it";
        if (message.Contains("already running world", StringComparison.Ordinal) || message.StartsWith("--listen", StringComparison.Ordinal)
            || message.Contains("already in use", StringComparison.Ordinal)) return message.Length > 300 ? message[..300] + "..." : message;
        return type switch
        {
            "System.IO.DirectoryNotFoundException" => "a folder of the Kenshi installation was not found: check that the Kenshi folder is complete (verify the game files in GOG or Steam)",
            "System.IO.FileNotFoundException" => "a file of the Kenshi installation was not found: check that the Kenshi folder is complete (verify the game files in GOG or Steam)",
            "System.UnauthorizedAccessException" => "Windows did not allow the host to read or write a file (permissions): move the kit to a folder you own, such as C:\\Games\\Crossroads",
            "System.Text.Json.JsonException" => "a world file is damaged or was edited",
            "System.IO.InvalidDataException" => "a world file is damaged",
            "System.OutOfMemoryException" => "the PC ran out of memory",
            "" => message.Length > 300 ? message[..300] + "..." : message,
            _ => "the host program stopped with an unexpected error (the details are in its log; a problem report includes them)",
        };
    }
}
