# Third-party software

The `licenses/` directory includes the license texts and notices for the desktop application and its runtime.

- SSH.NET — MIT — https://github.com/sshnet/SSH.NET
- FluentFTP — MIT — https://github.com/robinrodricks/FluentFTP
- BouncyCastle.Cryptography — MIT — https://github.com/bcgit/bc-csharp
- Microsoft.Web.WebView2 SDK and loader — Microsoft license and notices — https://www.nuget.org/packages/Microsoft.Web.WebView2
- Microsoft.Extensions.Logging.Abstractions and Microsoft.Extensions.DependencyInjection.Abstractions (if included by the resolved dependency graph) — MIT — https://github.com/dotnet/runtime
- Microsoft .NET and Windows Desktop runtime — MIT and third-party licenses — https://github.com/dotnet/runtime and https://github.com/dotnet/windowsdesktop

The local interface bundles [Vue](https://github.com/vuejs/core), [xterm.js and its fit add-on](https://github.com/xtermjs/xterm.js), and [Lucide icons](https://github.com/lucide-icons/lucide). Their versions and license texts are in [web-dependencies.md](ui/licenses/web-dependencies.md).

[Inter](ui/fonts/inter-OFL.txt) and [Space Grotesk](ui/fonts/space-grotesk-OFL.txt) are distributed under the SIL Open Font License 1.1.

Microsoft Edge WebView2 Runtime is installed separately and governed by Microsoft's runtime license terms.

The optional DB管理 package includes [MySqlConnector](https://github.com/mysql-net/MySqlConnector), [Npgsql](https://github.com/npgsql/npgsql), [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore), [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw), SQLite and [Microsoft.Data.SqlClient](https://github.com/dotnet/SqlClient). See the licenses and notices in the extension archive.
