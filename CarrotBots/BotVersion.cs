using System;
using System.Text;
using CarrotCoop;



/// <summary>Tells the game which CarrotCoop version the bots speak, so it doesn't warn about an older one.</summary>
internal static class BotVersion
{
    public const string Version = "0.19.5"; // keep in step with Plugin.Version

    public static void Send(ReliableChannel ch, Link l)
    {
        var v = Encoding.UTF8.GetBytes(Version);
        var b = new byte[4 + v.Length];
        BitConverter.TryWriteBytes(b, ch.Session);
        v.CopyTo(b, 4);
        ch.SendTo(l, MsgType.Version, b);
    }
}
