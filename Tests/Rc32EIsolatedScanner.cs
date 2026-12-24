using System.Diagnostics;
using System.Security;

namespace ZZZScannerNext.RegressionTests;

internal static partial class Program
{
    // Compile only in a fresh, ignored directory. Never replace scanner binaries or
    // attach to a running game. The synthetic entry point has no CLI scan mode.
    private static void RunIsolatedScanner(string name, Action<string> patch)
    {
        var root = Path.GetFullPath(".");
        if (!File.Exists(Path.Combine(root, "ZZZ-Scanner.Next.csproj")))
            throw new InvalidOperationException("Run the offline probe from the scanner repository root.");
        var work = Path.Combine(root, "Experiments", "1.0.54-rc3.2-e", "fault-reproduction",
            $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        Console.WriteLine($"Isolated probe: {Path.GetRelativePath(root, work)}");
        foreach (var folder in new[] { "Core", "Scanning", "Cleaning", "Ocr", "Interop", "WebSocket", "Ui", "Data", "." })
        {
            var files = Directory.EnumerateFiles(folder, folder == "Data" ? "*.json" : "*.cs",
                folder == "." ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories);
            foreach (var file in files)
            {
                var dest = Path.Combine(work, file);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
        }
        var refs = Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
            .Where(path => !Path.GetFileName(path).StartsWith("ZZZ-", StringComparison.OrdinalIgnoreCase))
            .Select(path => $"<Reference Include=\"{SecurityElement.Escape(path)}\" />");
        File.WriteAllText(Path.Combine(work, "Probe.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0-windows</TargetFramework>
                <UseWindowsForms>true</UseWindowsForms>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <OutputType>Exe</OutputType>
                <StartupObject>ZZZScannerNext.Scanning.TestEntry</StartupObject>
                <DefineConstants>RC_ISOLATED</DefineConstants>
              </PropertyGroup>
              <ItemGroup>
                {string.Join(Environment.NewLine, refs)}
                <None Update="Data/*.json" CopyToOutputDirectory="PreserveNewest" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(work, "NuGet.Config"),
            "<configuration><packageSources><clear /></packageSources></configuration>");
        patch(work);
        var build = Run("build", "Probe.csproj", "-c", "Release", "--disable-build-servers", "-p:NuGetAudit=false");
        if (build != 0) throw new InvalidOperationException($"{name}: isolated build failed ({build})");
        Environment.ExitCode = Run("bin/Release/net8.0-windows/Probe.dll");

        int Run(params string[] args)
        {
            var info = new ProcessStartInfo("dotnet") { WorkingDirectory = work, UseShellExecute = false };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            if (info.Environment.TryGetValue("RC32E_HANDOFF", out var handoff) && !string.IsNullOrWhiteSpace(handoff))
                info.Environment["RC32E_HANDOFF"] = Path.GetFullPath(handoff, root);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start dotnet.");
            if (!process.WaitForExit(180_000))
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException($"{name}: dotnet {args[0]} exceeded three minutes.");
            }
            return process.ExitCode;
        }
    }
}
