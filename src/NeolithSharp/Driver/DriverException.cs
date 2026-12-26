namespace NeolithSharp.Driver;

/// <summary>A fatal driver-level error (bad config, missing mudlib, socket failure).</summary>
public sealed class DriverException : System.Exception
{
    public DriverException(string message) : base(message) { }
    public DriverException(string message, System.Exception inner) : base(message, inner) { }
}
