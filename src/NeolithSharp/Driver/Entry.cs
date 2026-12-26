namespace NeolithSharp.Driver;

/// <summary>Process entry point: neolith-sharp [-f config] [-c] [-p] [--test dir]</summary>
public static class Entry
{
    public static int Main(string[] args)
    {
        // LPC compilation/interp. is recursive; a generous stack keeps deep
        // (but legitimate) mudlib code from crashing the driver. Depth caps
        // in the parser/compiler still reject pathological nesting cleanly.
        int result = 1;
        var t = new System.Threading.Thread(() => result = DriverMain.Run(args), 64 * 1024 * 1024);
        t.Start();
        t.Join();
        return result;
    }
}
