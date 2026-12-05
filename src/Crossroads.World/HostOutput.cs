// Kenshi: Crossroads C11 assignment 5. GPL-3.0-or-later.
// `--log <file>`: a host the game started runs as a process of its own (it outlives the game, docs/c11-main-menu.md). Its JSON lines go to the
// log file and its errors to the .err file beside it, where the game reads the host's status; its window keeps a few plain lines for the player.
using System.Net;

namespace Crossroads.Play;

static class HostOutput
{
    public static void Redirect(string log, string mode, string name, IPAddress listen, int port)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        var window = Console.Out;
        var lines = new StreamWriter(new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
        var errors = new StreamWriter(new FileStream(Path.ChangeExtension(log, ".err"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
        Console.SetOut(TextWriter.Synchronized(lines));
        Console.SetError(TextWriter.Synchronized(errors));
        try { Console.Title = $"Crossroads host - {name}"; }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException or InvalidOperationException) { }
        try
        {
            window.WriteLine("Kenshi: Crossroads - the host of world " + name + (mode == "host" ? $" ({listen}:{port})" : ""));
            if (mode == "host")
            {
                window.WriteLine("This window is the world: it keeps running when you leave the game or close it, and players can join while it runs.");
                window.WriteLine("Stop it from the game (Multiplayer > Manage worlds > Stop host), or press Ctrl+C here. Committed progress is kept.");
            }
            window.WriteLine("Log: " + log);
            window.Flush();
        }
        catch (IOException) { }
    }
}
