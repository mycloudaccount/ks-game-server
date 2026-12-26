using LegacyExtract;

// #155 legacy extractor. Read-only by design. Real S3 transport is not part of this change, so the
// only runnable command is the network-off check suite. inventory/stage/verify refuse until a
// separately approved transport and a signed-off dev manifest exist.
switch (args)
{
    case ["check"]:
        try { return await Checks.RunAsync(); }
        catch (InvalidOperationException failure) { Console.Error.WriteLine(failure.Message); return 1; }
    case ["inventory" or "stage" or "verify", ..]:
        Console.Error.WriteLine("No approved transport is configured. Use 'check' for the offline suite.");
        return 2;
    default:
        Console.Error.WriteLine("usage: LegacyExtract check");
        return 64;
}
