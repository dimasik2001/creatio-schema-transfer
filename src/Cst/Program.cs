using Cst;

// Exit codes: 0 ok, 1 usage/config, 2 validation (export or import checks), 3 missing dependencies,
// 4 installation failed, 5 compilation errors, 10 unexpected error.
// Invariant culture as before: InvariantGlobalization is off because Microsoft.Data.SqlClient (db-dump-restore) refuses it.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
// Errors never close the window unread: an exception nothing caught goes to cst-crash-*.log, and a window that would
// close with cst waits for a key after any error.
Crash.Install();
return await ConsoleHost.RunAsync(args, Cli.RunAsync);
