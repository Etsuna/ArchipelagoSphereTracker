using System.Runtime.CompilerServices;

internal static class SqliteRuntime
{
    [ModuleInitializer]
    internal static void Initialize()
    {
#if AST_SINGLE_FILE
        // Bundled native assets are resolved by .NET. SQLite's legacy XML lookup
        // and pre-loader use Assembly.CodeBase, which is unavailable in a bundle.
        Environment.SetEnvironmentVariable("No_SQLiteXmlConfigFile", "1");
        Environment.SetEnvironmentVariable("No_PreLoadSQLite", "1");
#endif
    }
}
