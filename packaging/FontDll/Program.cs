// Writes TJ2225.DLL, the driver's font metrics and halftone pattern, to the path given.
if (args.Length != 1)
{
    Console.Error.WriteLine("usage: FontDll <path to TJ2225.DLL>");
    return 2;
}
File.WriteAllBytes(args[0], ThinkJetGpib.Driver.FontMetrics.BuildResourceDll());
Console.WriteLine($"Wrote {args[0]}");
return 0;
