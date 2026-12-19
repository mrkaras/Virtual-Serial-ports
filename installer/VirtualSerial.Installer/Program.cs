// Builds the VirtualSerial MSI.
//
//   dotnet run --project installer/VirtualSerial.Installer -- --app <published apps> --driver <driver package>
//                                                            [--version 1.2.3] [--out <folder>]
//
// Uses WixSharp (MIT) with the WiX Toolset pinned to v5.0.2: WiX v6 and later are covered by the
// Open Source Maintenance Fee, v5 is plain MS-RL. See installer/README.md.

using System;
using System.IO;
using System.Linq;
using System.Text;
using WixSharp;
using WixSharp.CommonTasks;
using File = WixSharp.File;

static class Program
{
    const string WixVersion = "5.0.2";

    // Never change: Windows uses it to recognise upgrades of the same product.
    static readonly Guid UpgradeCode = new Guid("6F1B7C2E-4A0D-4D8B-9E35-2C7A9B51E0D4");

    static int Main(string[] args)
    {
        try
        {
            string app = Arg(args, "--app") ?? throw new ArgumentException("--app <folder with the published applications> is required");
            string driver = Arg(args, "--driver") ?? throw new ArgumentException("--driver <folder with vsport.inf/.dll/.cat> is required");
            string version = Arg(args, "--version") ?? "1.0.0";
            string outDir = Arg(args, "--out") ?? Path.Combine(RepoRoot(), "artifacts", "installer");
            Build(Path.GetFullPath(app), Path.GetFullPath(driver), version, Path.GetFullPath(outDir));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 1;
        }
    }

    static void Build(string app, string driver, string version, string outDir)
    {
        string repo = RepoRoot();
        foreach (var f in new[] { "VirtualSerial.Service.exe", "VirtualSerial.Gui.exe", "vsp.exe", "appsettings.json" })
            if (!System.IO.File.Exists(Path.Combine(app, f))) throw new FileNotFoundException($"{f} not found in {app}");
        foreach (var f in new[] { "vsport.inf", "vsport.dll", "vsport.cat" })
            if (!System.IO.File.Exists(Path.Combine(driver, f))) throw new FileNotFoundException($"{f} not found in {driver}");

        // MSI versions have three parts (a fourth is ignored for upgrades): 1.2.3 or 1.2.3.4.
        var msiVersion = new Version(version.Split('-', '+')[0]);

        // Pin the toolset: never let WixSharp pick up a newer (fee-covered) WiX or WiX extension.
        string wix = WixTools.GlobalWixVersion?.ToString() ?? "(none)";
        if (!wix.StartsWith(WixVersion))
            throw new Exception($"wix.exe {wix} found; this installer is pinned to WiX {WixVersion} (dotnet tool install -g wix --version {WixVersion}).");
        WixExtension.UI.PreferredVersion = WixVersion;
        WixExtension.Util.PreferredVersion = WixVersion;
        WixExtension.NetFx.PreferredVersion = WixVersion;

        var core = new Feature("VirtualSerial", "The VirtualSerial service, the VirtualSerial app and the vsp command line tool.", true, false)
        {
            Id = "CoreFeature",
            Display = FeatureDisplay.expand,
        };
        var driverFeature = new Feature("Virtual COM port driver",
            "The vsport driver that creates virtual COM ports. Signed on this computer with a local certificate. " +
            "Needed for virtual ports; TCP, UDP, pipe and existing-port devices work without it.", true, true)
        {
            Id = "DriverFeature",
        };
        core.Add(driverFeature);

        string[] special = { "VirtualSerial.Service.exe", "VirtualSerial.Gui.exe", "appsettings.json" };
        string scripts = Path.Combine(repo, "scripts");

        var project = new Project("VirtualSerial",
            new Dir(@"%ProgramFiles64Folder%\VirtualSerial",
                new File(core, Path.Combine(app, "VirtualSerial.Service.exe"),
                    new ServiceInstaller
                    {
                        Name = "VirtualSerial",
                        DisplayName = "VirtualSerial",
                        Description = "Virtual serial ports, port sharing, TCP/UDP/pipe redirection and monitoring.",
                        Account = "LocalSystem",
                        StartOn = SvcEvent.Install,
                        StopOn = SvcEvent.InstallUninstall_Wait,
                        RemoveOn = SvcEvent.Uninstall_Wait,
                        Vital = true,
                        FirstFailureActionType = FailureActionType.restart,
                        SecondFailureActionType = FailureActionType.restart,
                        ThirdFailureActionType = FailureActionType.restart,
                        RestartServiceDelayInSeconds = 5,
                        ResetPeriodInDays = 1,
                    }),
                new File(core, Path.Combine(app, "VirtualSerial.Gui.exe"),
                    new FileShortcut(core, "VirtualSerial", "%ProgramMenuFolder%") { Description = "Virtual serial ports and monitoring" }),
                // Keep the user's settings (ControlAccess etc.) on upgrades.
                new File(core, Path.Combine(app, "appsettings.json")) { Attributes = { ["Component:NeverOverwrite"] = "yes" } },
                new Files(core, Path.Combine(app, "*.*"), f => !special.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                                                             && !f.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)),
                new Dir(core, "scripts",
                    new File(core, Path.Combine(scripts, "install-driver.ps1")),
                    new File(core, Path.Combine(scripts, "uninstall-driver.ps1"))),
                new Dir(driverFeature, "driver",
                    new File(driverFeature, Path.Combine(driver, "vsport.inf")),
                    new File(driverFeature, Path.Combine(driver, "vsport.dll")),
                    new File(driverFeature, Path.Combine(driver, "vsport.cat")))),
            // vsp on the PATH for every user.
            new EnvironmentVariable(core, "PATH", "[INSTALLDIR]") { System = true, Part = EnvVarPart.last, Permanent = false },
            // Sign (with a local certificate) and stage the driver, before the service starts and creates ports.
            new WixQuietExecAction(new Id("InstallDriver"), PowerShell,
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"[INSTALLDIR]scripts\\install-driver.ps1\" -DriverPath \"[INSTALLDIR]driver\" -NoDownload",
                    Return.check, When.Before, Step.StartServices, new Condition("&DriverFeature=3"))
            {
                Execute = Execute.deferred,
                Impersonate = false,
            },
            // Remove virtual port devices and the driver package after the service has stopped, before its files go.
            // A major upgrade removes the old version after installing the new one: skip it then (UPGRADINGPRODUCTCODE).
            new WixQuietExecAction(new Id("UninstallDriver"), PowerShell,
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"[INSTALLDIR]scripts\\uninstall-driver.ps1\" -RemoveCertificate",
                    Return.ignore, When.Before, Step.RemoveFiles, new Condition("(!DriverFeature=3) AND (&DriverFeature=2) AND (NOT UPGRADINGPRODUCTCODE)"))
            {
                Execute = Execute.deferred,
                Impersonate = false,
            });

        project.GUID = UpgradeCode;
        project.Version = msiVersion;
        project.ProductId = Guid.NewGuid();   // every build is a new product, so it always upgrades the installed one
        project.InstallerVersion = 500;
        project.Platform = Platform.x64;
        project.Scope = InstallScope.perMachine;
        project.DefaultFeature = core;
        project.OutFileName = $"VirtualSerial-{version}-x64";
        project.OutDir = outDir;
        project.UI = WUI.WixUI_FeatureTree;
        project.LicenceFile = WriteLicenceRtf(Path.Combine(repo, "LICENSE"), outDir);
        project.MajorUpgrade = new MajorUpgrade
        {
            // Install the new files first, then remove the old version: unchanged components (and appsettings.json) stay.
            Schedule = UpgradeSchedule.afterInstallExecute,
            DowngradeErrorMessage = "A newer version of VirtualSerial is already installed.",
            AllowSameVersionUpgrades = true,
        };

        project.ControlPanelInfo.Manufacturer = "VirtualSerial";
        project.ControlPanelInfo.ProductIcon = Path.Combine(repo, "src", "VirtualSerial.Gui", "Assets", "app.ico");
        project.ControlPanelInfo.UrlInfoAbout = "https://github.com/mrkaras/Virtual-Serial-ports";
        project.ControlPanelInfo.HelpLink = "https://github.com/mrkaras/Virtual-Serial-ports/issues";
        project.ControlPanelInfo.Comments = "Virtual serial ports, port sharing, TCP/UDP/pipe redirection and monitoring.";

        RequireDesktopRuntime(project);

        project.PreserveTempFiles = Environment.GetEnvironmentVariable("VSP_KEEP_WXS") == "1";

        Directory.CreateDirectory(outDir);
        string msi = project.BuildMsi();
        if (msi == null || !System.IO.File.Exists(msi)) throw new Exception("The MSI was not built (see the WiX output above).");
        Console.WriteLine("Built " + msi);
    }

    // The apps are framework-dependent: the .NET 10 Desktop Runtime (x64) is installed separately, from Microsoft.
    // It also contains the base .NET runtime the service and vsp use. The check follows the apps' own
    // roll-forward rule (any 10.x at or above 10.0.0), so a patched or newer 10.x runtime is fine.
    const string DotNetDownload = "https://dotnet.microsoft.com/download/dotnet/10.0";

    static void RequireDesktopRuntime(Project project)
    {
        project.Include(WixExtension.NetFx);
        project.WixSourceGenerated += doc =>
        {
            var netfx = System.Xml.Linq.XNamespace.Get(WixExtension.NetFx.XmlNamespace);
            var package = doc.Root!.Elements().First(e => e.Name.LocalName == "Package");
            package.Add(new System.Xml.Linq.XElement(netfx + "DotNetCompatibilityCheck",
                new System.Xml.Linq.XAttribute("Property", "DOTNET_DESKTOP_10"),
                new System.Xml.Linq.XAttribute("RuntimeType", "desktop"),
                new System.Xml.Linq.XAttribute("Platform", "x64"),
                new System.Xml.Linq.XAttribute("Version", "10.0.0"),
                new System.Xml.Linq.XAttribute("RollForward", "minor")));
        };
        // The check sets the property to 0 when a compatible runtime is present.
        project.LaunchConditions.Add(new LaunchCondition("Installed OR DOTNET_DESKTOP_10 = \"0\"",
            "VirtualSerial needs the .NET 10 Desktop Runtime (x64), which is not installed. " +
            "Download it from Microsoft: " + DotNetDownload + " (choose \".NET Desktop Runtime\", x64), install it, then run this setup again."));
    }

    const string PowerShell = @"[System64Folder]WindowsPowerShell\v1.0\powershell.exe";

    static string WriteLicenceRtf(string licence, string outDir)
    {
        var rtf = new StringBuilder(@"{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\fs18 ");
        foreach (char c in System.IO.File.ReadAllText(licence))
        {
            switch (c)
            {
                case '\\': rtf.Append(@"\\"); break;
                case '{': rtf.Append(@"\{"); break;
                case '}': rtf.Append(@"\}"); break;
                case '\r': break;
                case '\n': rtf.Append(@"\par ").Append('\n'); break;
                default:
                    if (c > 127) rtf.Append(@"\u").Append((int)c).Append('?');
                    else rtf.Append(c);
                    break;
            }
        }
        rtf.Append('}');
        Directory.CreateDirectory(outDir);
        string path = Path.Combine(outDir, "License.rtf");
        System.IO.File.WriteAllText(path, rtf.ToString(), Encoding.ASCII);
        return path;
    }

    static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !System.IO.File.Exists(Path.Combine(dir.FullName, "VirtualSerial.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root (VirtualSerial.sln) not found.");
    }
}
