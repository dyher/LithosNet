using NeolithSharp.Driver;

// Console host entry point. LPC compilation/interp. is recursive; a
// generous stack keeps deep (but legitimate) mudlib code from crashing
// the driver. Depth caps in the parser/compiler still reject
// pathological nesting cleanly.
int result = 1;
var t = new Thread(() => result = DriverMain.Run(args), 64 * 1024 * 1024);
t.Start();
t.Join();
return result;
