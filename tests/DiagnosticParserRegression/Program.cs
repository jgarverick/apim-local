using ApimLocal.Configuration;

var diagnostic = ConfigDiagnostic.Parse(
    @"C:\workspace\apis\shop\policy.xml:17 > inbound > set-header: unsupported policy",
    "warning");

if (diagnostic.File != @"C:\workspace\apis\shop\policy.xml"
    || diagnostic.Line != 17
    || diagnostic.Message != "unsupported policy"
    || diagnostic.Severity != "warning")
{
    throw new InvalidOperationException($"Windows path diagnostic was parsed incorrectly: {diagnostic}");
}

Console.WriteLine("Windows drive-path diagnostic check passed.");
