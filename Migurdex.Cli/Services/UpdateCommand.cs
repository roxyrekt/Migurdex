using Microsoft.Extensions.DependencyInjection;
using SharpCompress.Compressors.Xz;
using Spectre.Console;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Migurdex.Cli.Services;

public static class UpdateCommand
{
    private readonly record struct UpdateApplyResult(int Status, List<string> Deferred);

    [DllImport("libc", EntryPoint = "execvp", SetLastError = true)]
    private static extern int execvp(string file, IntPtr[] argv);

    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        var     checkOnly  = false;
        var     assumeYes  = false;
        var     noRestart  = false;
        var     showHelp   = false;
        string? channelArg = null;

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.Equals("--check", StringComparison.OrdinalIgnoreCase))
            {
                checkOnly = true;
            }
            else if (a.Equals("--no-restart", StringComparison.OrdinalIgnoreCase))
            {
                noRestart = true;
            }
            else if (a is "--yes" or "-y")
            {
                assumeYes = true;
            }
            else if (a is "--help" or "-h")
            {
                showHelp = true;
            }
            else if (a.Equals("--channel", StringComparison.OrdinalIgnoreCase))
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]))
                {
                    AnsiConsole.MarkupLine("[red]--channel için değer gerekli (stable|prerelease|nightly).[/]");
                    return 2;
                }

                channelArg = args[i];
            }
            else
            {
                AnsiConsole.MarkupLine($"[red]Bilinmeyen bayrak:[/] {a}");
                return 2;
            }
        }

        if (showHelp)
        {
            Help();
            return 0;
        }

        var updateService = services.GetRequiredService<IUpdateService>();
        var configService = services.GetRequiredService<IConfigurationService>();

        UpdateCheckResult? result = null;
        await AnsiConsole.Status()
                         .Spinner(Spinner.Known.Dots)
                         .StartAsync("Sürüm kontrol ediliyor...",
                                     async _ =>
                                     {
                                         result = await updateService.CheckForUpdatesAsync(true, channelArg);
                                     });

        if (result is null)
        {
            AnsiConsole.MarkupLine("[red]Sürüm kontrolü yapılamadı (çevrimdışı olabilir).[/]");
            return 1;
        }

        AnsiConsole.MarkupLine($"[grey]Mevcut:[/] v{Markup.Escape(result.CurrentVersion)}  "
                               + $"[grey]Son:[/] v{Markup.Escape(result.LatestVersion)}"
                               + (result.IsPrerelease ? " [yellow](pre-release)[/]" : ""));

        if (!result.IsUpdateAvailable)
        {
            AnsiConsole.MarkupLine("[green]Zaten güncelsin.[/]");
            return 0;
        }

        PrintNotes(result);

        if (checkOnly)
        {
            AnsiConsole.MarkupLine("[cyan]Güncellemek için:[/] migurdex update");
            return 0;
        }

        var installType = updateService.DetectInstallType();
        if (installType != InstallType.Managed)
        {
            PrintManualInstructions(installType, result);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(result.AssetUrl) || string.IsNullOrWhiteSpace(result.AssetName))
        {
            AnsiConsole.MarkupLine("[yellow]Bu platform için paket bulunamadı, manuel kurun:[/]");
            AnsiConsole.WriteLine(result.ReleaseUrl);
            return 2;
        }

        if (updateService.IsMpvRunning()
            && !assumeYes
            && !AnsiConsole.Confirm("MPV çalışıyor görünüyor. Oynatma bölünebilir, yine de devam edilsin mi?", false))
        {
            return 0;
        }

        if (!assumeYes
            && !AnsiConsole.Confirm($"v{result.LatestVersion} kurulsun mu? (API kısa süreliğine durur)"))
        {
            return 0;
        }

        var apply = await ApplyUpdateAsync(result);
        if (apply.Status == 2
            && apply.Deferred.Count > 0
            && TryScheduleDeferredApply(apply.Deferred, !noRestart))
        {
            return 0;
        }

        if (apply.Status != 0)
        {
            return apply.Status;
        }

        if (result.LatestVersion.StartsWith("nightly@", StringComparison.Ordinal))
        {
            configService.Config.SkippedVersion = result.LatestVersion;
            try
            {
                configService.Save();
            }
            catch
            {
                // ignored
            }
        }

        if (!noRestart && !Console.IsInputRedirected)
        {
            AnsiConsole.MarkupLine("[cyan]Yeni sürümle yeniden başlatılıyor...[/]");
            RestartIntoNewVersion();
        }

        return 0;
    }

    private static void PrintNotes(UpdateCheckResult result)
    {
        if (string.IsNullOrWhiteSpace(result.ReleaseNotes))
        {
            return;
        }

        var notes = result.ReleaseNotes.Trim();
        if (notes.Length > 800)
        {
            notes = notes[..800].TrimEnd() + "...";
        }

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[grey]Sürüm notları:[/]");
        AnsiConsole.WriteLine(notes);
        AnsiConsole.WriteLine();
    }

    private static void PrintManualInstructions(InstallType type, UpdateCheckResult result)
    {
        switch (type)
        {
            case InstallType.AppImage:
                AnsiConsole.MarkupLine("[yellow]AppImage içi güncelleme desteklenmiyor. Şunlardan birini yapın:[/]");
                AnsiConsole.WriteLine("  1) AppImageUpdate ile güncelle (zsync destekli)");
                AnsiConsole.WriteLine("  2) Yeni .AppImage dosyasını indirip eskisiyle değiştirin:");
                break;
            case InstallType.SystemPackage:
                AnsiConsole.MarkupLine(
                    "[yellow]Sistem paketi (.deb/.rpm) ile kurulum tespit edildi. Yeni sürüm paketini indirip paket yöneticinizle güncelleyin:[/]");
                break;
            case InstallType.Nix:
                AnsiConsole.MarkupLine("[yellow]Nix kurulumu tespit edildi. Güncellemek için:[/]");
                AnsiConsole.WriteLine("  nix flake update");
                break;
            case InstallType.Scoop:
                AnsiConsole.MarkupLine("[yellow]Scoop kurulumu tespit edildi. Güncellemek için:[/]");
                AnsiConsole.WriteLine("  scoop update migurdex");
                break;
            case InstallType.WinGet:
                AnsiConsole.MarkupLine("[yellow]WinGet kurulumu tespit edildi. Güncellemek için:[/]");
                AnsiConsole.WriteLine("  winget upgrade roxyrekt.Migurdex");
                break;
            case InstallType.Source:
                AnsiConsole.MarkupLine("[yellow]Kaynak kurulum tespit edildi, paket güncellenemez. Şunu yapın:[/]");
                AnsiConsole.WriteLine("  git pull && ./build.sh");
                break;
            default:
                AnsiConsole.MarkupLine("[yellow]Kurulum dizini tanınamadı, manuel kurun:[/]");
                break;
        }

        AnsiConsole.WriteLine($"  {result.ReleaseUrl}");
    }

    private static async Task<UpdateApplyResult> ApplyUpdateAsync(UpdateCheckResult result)
    {
        var installRoot = InstallLayout.ResolveInstallRoot();
        var tmpDir      = Path.Combine(Path.GetTempPath(), $"migurdex-update-{Guid.NewGuid():N}");
        var deferred    = new List<string>();

        CleanStaleWorkDirs();
        Directory.CreateDirectory(tmpDir);

        try
        {
            StopApiDaemon();

            if (result.Delta is { } delta)
            {
                var deltaStatus = await TryApplyDeltaAsync(result, delta, installRoot, tmpDir, deferred);
                if (deltaStatus == 0)
                {
                    return new UpdateApplyResult(0, deferred);
                }

                if (deltaStatus == 2)
                {
                    return new UpdateApplyResult(2, deferred);
                }

                AnsiConsole.MarkupLine("[yellow]Delta uygulanamadi, tam pakete geçiliyor...[/]");
            }

            var status = await ApplyFullArchiveAsync(result, installRoot, tmpDir, deferred);

            return new UpdateApplyResult(status, deferred);
        }
        finally
        {
            try
            {
                Directory.Delete(tmpDir, true);
            }
            catch
            {
                // ignored
            }
        }
    }

    private static bool TryScheduleDeferredApply(List<string> deferred, bool relaunch)
    {
        var target  = relaunch ? BuildRelaunchTarget() : null;
        var exe     = target?.File;
        var args    = target?.Args ?? [];

        if (!FileSwap.ScheduleDeferredApply(deferred, exe, args))
        {
            return false;
        }

        AnsiConsole.MarkupLine(relaunch
                                   ? "[cyan]Kilitli dosyalar çıkışta uygulanacak ve yeni sürüm açılacak.[/]"
                                   : "[cyan]Kilitli dosyalar çıkışta uygulanacak.[/]");

        return true;
    }

    private static async Task<int> TryApplyDeltaAsync(UpdateCheckResult result,
        BlobDelta                                                       delta,
        string                                                          installRoot,
        string                                                          tmpDir,
        List<string>                                                    deferred)
    {
        try
        {
            AnsiConsole.MarkupLine($"[cyan]Delta paketi okunuyor:[/] {delta.Name}"
                                   + (delta.Size > 0 ? $" ({delta.Size / 1024 / 1024} MB)" : ""));

            using var http = new HttpClient();
            http.Timeout = TimeSpan.FromMinutes(30);
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "migurdex");

            var (location, manifest) =
                await DeltaArchive.OpenAsync(http, delta.Url, tmpDir, CancellationToken.None)
                                   .ConfigureAwait(false);

            using var _ = location;

            if (manifest.Runtime.Length > 0
                && !manifest.Runtime.Equals(RuntimeId(), StringComparison.OrdinalIgnoreCase))
            {
                AnsiConsole.MarkupLine($"[yellow]Manifest runtime uyuşmuyor ({manifest.Runtime}).[/]");

                return 1;
            }

            AnsiConsole.MarkupLine($"[cyan]Delta uygulanıyor:[/] {manifest.Paths.Count} dosya, "
                                   + $"{manifest.Blobs.Count} benzersiz blob");

            var blobResult = await BlobStoreUpdater.ApplyAsync(delta.Url,
                                                               location.PayloadStart,
                                                               location.LocalPath,
                                                               location.TotalBytes,
                                                               installRoot,
                                                               manifest,
                                                               tmpDir)
                                                   .ConfigureAwait(false);

            AnsiConsole.MarkupLine($"[green]Güncellendi:[/] {blobResult.Written} dosya yazıldı, "
                                   + $"{blobResult.Reused} dosya zaten günceldi"
                                   + (blobResult.Deleted > 0 ? $", {blobResult.Deleted} eski dosya silindi" : "")
                                   + $". ({blobResult.BytesDownloaded / 1024} KB indirildi)");

            RefreshSharedRuntime(installRoot);

            if (blobResult.Deferred.Count > 0)
            {
                AnsiConsole.MarkupLine("[yellow]Kilitli olduğu için yazılamayan dosya:[/]");
                foreach (var f in blobResult.Deferred)
                {
                    AnsiConsole.WriteLine($"  {f}");
                    deferred.Add(f[..^4]);
                }

                return 2;
            }

            return 0;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[yellow]Delta hatası: {Markup.Escape(ex.Message)}[/]");

            return 1;
        }
    }

    private static async Task<int> ApplyFullArchiveAsync(UpdateCheckResult result,
        string                                                          installRoot,
        string                                                          tmpDir,
        List<string>                                                    deferred)
    {
        var archivePath = Path.Combine(tmpDir, result.AssetName!);
        AnsiConsole.MarkupLine($"[cyan]İndiriliyor:[/] {result.AssetName}"
                               + (result.AssetSize is > 0
                                      ? $" ({result.AssetSize / 1024 / 1024} MB)"
                                      : ""));

        if (!await DownloadFileAsync(result.AssetUrl!, archivePath))
        {
            AnsiConsole.MarkupLine("[red]Paket indirilemedi.[/]");

            return 1;
        }

        if (!await VerifyChecksumAsync(result, archivePath))
        {
            return 1;
        }

        var extractDir = Path.Combine(tmpDir, "extracted");
        Directory.CreateDirectory(extractDir);

        AnsiConsole.MarkupLine("[cyan]Paket açılıyor...[/]");
        try
        {
            ExtractArchive(archivePath, extractDir);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Paket açılamadı: {Markup.Escape(ex.Message)}[/]");

            return 1;
        }

        var (copied, locked, backedUp) = CopyTree(FindPayloadRoot(extractDir), installRoot);
        AnsiConsole.MarkupLine($"[green]Güncellendi:[/] {copied} dosya yazıldı.");

        RefreshSharedRuntime(installRoot);

        if (backedUp.Count > 0)
        {
            AnsiConsole.MarkupLine("[grey]Önceki sürüm yedeği:[/]");
            foreach (var f in backedUp)
            {
                AnsiConsole.WriteLine($"  {f}");
            }
        }

        if (locked.Count > 0)
        {
            AnsiConsole.MarkupLine("[yellow]Kilitli olduğu için yazılamayan dosya:[/]");
            foreach (var f in locked)
            {
                AnsiConsole.WriteLine($"  {f}");
                deferred.Add(f);
            }

            return 2;
        }

        return 0;
    }

    private static void RefreshSharedRuntime(string installRoot)
    {
        if (!InstallLayout.CanShareRuntime(installRoot))
        {
            return;
        }

        var cliDir = InstallLayout.ResolveCliDir(installRoot);
        var apiDir = InstallLayout.ResolveApiDir(installRoot);
        var (linked, saved) = HardLinkDeduplicator.Run(cliDir, apiDir);
        if (linked > 0)
        {
            AnsiConsole.MarkupLine($"[grey]{linked} paylaşılan dosya hardlink'lendi "
                                   + $"({saved / 1024 / 1024} MB tasarruf).[/]");
        }

        InstallLayout.EnsureRootLauncher(installRoot);
    }

    private static string RuntimeId()
    {
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

        return OperatingSystem.IsWindows() ? $"win-{arch}" : $"linux-{arch}";
    }

    private static void CleanStaleWorkDirs()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);

            foreach (var dir in Directory.EnumerateDirectories(Path.GetTempPath(), "migurdex-update-*"))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    {
                        Directory.Delete(dir, true);
                    }
                }
                catch
                {
                    // ignored
                }
            }
        }
        catch
        {
            // ignored
        }
    }

    private static void StopApiDaemon()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("Migurdex.Api"))
            {
                try
                {
                    p.Kill();
                }
                catch
                {
                    // ignored
                }
            }

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                if (Process.GetProcessesByName("Migurdex.Api").Length == 0)
                {
                    break;
                }

                Thread.Sleep(200);
            }
        }
        catch
        {
            // ignored
        }
    }

    private static async Task<bool> DownloadFileAsync(string url, string destPath)
    {
        try
        {
            using var client = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "migurdex");

            await using var src = await client.GetStreamAsync(url);
            await using var dst = File.Create(destPath);
            await src.CopyToAsync(dst);

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> VerifyChecksumAsync(UpdateCheckResult result, string archivePath)
    {
        if (string.IsNullOrWhiteSpace(result.ChecksumUrl))
        {
            AnsiConsole.MarkupLine("[yellow]Sağlama dosyası yok, doğrulama atlandı.[/]");
            return true;
        }

        try
        {
            using var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "migurdex");

            var     text     = await client.GetStringAsync(result.ChecksumUrl);
            string? expected = null;
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Split((char[]) [' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && parts[^1].Trim().Equals(result.AssetName, StringComparison.OrdinalIgnoreCase))
                {
                    expected = parts[0].Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(expected))
            {
                AnsiConsole.MarkupLine("[yellow]Paket sağlama listesinde yok, doğrulama atlandı.[/]");
                return true;
            }

            await using var fs     = File.OpenRead(archivePath);
            var             actual = Convert.ToHexString(await SHA256.HashDataAsync(fs));

            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                AnsiConsole.MarkupLine("[red]Sağlama uyuşmadı, güncelleme iptal edildi![/]");
                return false;
            }

            AnsiConsole.MarkupLine("[green]Sağlama doğrulandı.[/]");
            return true;
        }
        catch
        {
            AnsiConsole.MarkupLine("[yellow]Sağlama indirilemedi, doğrulama atlandı.[/]");
            return true;
        }
    }

    internal static void ExtractArchive(string archivePath, string destDir)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archivePath, destDir, true);
            return;
        }

        if (archivePath.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
        {
            // SharpCompress'in XZStream'i tamamen managed (native liblzma gerekmez),
            // bu yuzden Windows'ta da calisir. TarFile hardlink ve symlink
            // girdilerini kurar (ExtractAsHardLink).
            using var xzFs = File.OpenRead(archivePath);
            using var xz   = new XZStream(xzFs);
            TarFile.ExtractToDirectory(xz, destDir, true);
            return;
        }

        using var fs = File.OpenRead(archivePath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gz, destDir, true);
    }

    private static string FindPayloadRoot(string extractDir)
    {
        var entries = Directory.GetFileSystemEntries(extractDir);
        if (entries.Length == 1 && Directory.Exists(entries[0]))
        {
            var inner = Directory.GetFileSystemEntries(entries[0]);
            if (inner.Any(e => Path.GetFileName(e).Equals("api", StringComparison.OrdinalIgnoreCase)))
            {
                return entries[0];
            }
        }

        return extractDir;
    }

    private static (int Copied, List<string> Deferred, List<string> BackedUp) CopyTree(string src, string dst)
    {
        var deferred = new List<string>();
        var backedUp = new List<string>();
        var copied   = 0;

        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel  = Path.GetRelativePath(src, file);
            var dest = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

            var staged = dest + ".new";

            try
            {
                File.Copy(file, staged, true);
            }
            catch
            {
                continue;
            }

            if (FileSwap.TryReplace(staged, dest))
            {
                copied++;

                continue;
            }

            deferred.Add(rel);
            backedUp.Add(rel + ".new");
        }

        MakeExecutable(InstallLayout.ResolveCliDir(dst), "migurdex");
        MakeExecutable(InstallLayout.ResolveApiDir(dst),
                       OperatingSystem.IsWindows() ? "Migurdex.Api.exe" : "Migurdex.Api");

        return (copied, deferred, backedUp);
    }

    internal static void CopyReplacing(string src, string dest)
    {
        if (OperatingSystem.IsWindows())
        {
            File.Copy(src, dest, true);

            return;
        }

        var tmp = dest + ".tmp";

        try
        {
            File.Copy(src, tmp, true);
            File.Move(tmp, dest, true);
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* ignored */ }
        }
    }

    private static void MakeExecutable(string dir, string name)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
            {
                File.SetUnixFileMode(path,
                                     UnixFileMode.UserRead
                                     | UnixFileMode.UserWrite
                                     | UnixFileMode.UserExecute
                                     | UnixFileMode.GroupRead
                                     | UnixFileMode.GroupExecute
                                     | UnixFileMode.OtherRead
                                     | UnixFileMode.OtherExecute);
            }
        }
        catch
        {
            // ignored
        }
    }

    public static void RestartIntoNewVersion(string[]? extraArgs = null)
    {
        var target = BuildRelaunchTarget(extraArgs);
        if (target is null)
        {
            return;
        }

        var (targetFile, targetArgs) = target.Value;

        Console.Write("\x1b[?25h");

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var argv = new List<string>
                {
                    targetFile
                };
                argv.AddRange(targetArgs);

                var ptrs = new IntPtr[argv.Count + 1];
                for (var i = 0; i < argv.Count; i++)
                {
                    ptrs[i] = Marshal.StringToHGlobalAnsi(argv[i]);
                }

                ptrs[argv.Count] = IntPtr.Zero;

                execvp(targetFile, ptrs);

                for (var i = 0; i < argv.Count; i++)
                {
                    Marshal.FreeHGlobal(ptrs[i]);
                }
            }
            catch
            {
                // ignored
            }
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName         = targetFile,
                UseShellExecute  = false,
                CreateNoWindow   = false,
                WorkingDirectory = Environment.CurrentDirectory
            };

            foreach (var arg in targetArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            var proc = Process.Start(psi);
            if (proc != null)
            {
                proc.WaitForExit();
                Environment.Exit(proc.ExitCode);
            }
        }
        catch
        {
            // ignored
        }
    }

    private static (string File, string[] Args)? BuildRelaunchTarget(string[]? extraArgs = null)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
        {
            return null;
        }

        var isDotnetHost = Path.GetFileNameWithoutExtension(exe)
                               .Equals("dotnet", StringComparison.OrdinalIgnoreCase);

        string targetFile;
        var    targetArgs = new List<string>();

        if (isDotnetHost)
        {
            targetFile = exe;
            var dllPath = Path.Combine(AppContext.BaseDirectory, "migurdex.dll");
            if (!File.Exists(dllPath))
            {
                return null;
            }

            targetArgs.Add(dllPath);
        }
        else
        {
            targetFile = exe;
        }

        targetArgs.Add("--no-update-check");
        if (extraArgs is { Length: > 0 })
        {
            targetArgs.AddRange(extraArgs);
        }

        return (targetFile, targetArgs.ToArray());
    }

    private static void Help()
    {
        AnsiConsole.WriteLine(
            "Kullanım: migurdex update [--check] [--channel stable|prerelease|nightly] [-y] [--no-restart]");
        AnsiConsole.WriteLine("  (bayraksız)    Yeni sürüm varsa indirip kurar ve yeniden başlatır (onaylı).");
        AnsiConsole.WriteLine("  --check        Sadece kontrol eder, kurmaz.");
        AnsiConsole.WriteLine("  --channel      Bu seferlik kanal seçer, ayarı değiştirmez.");
        AnsiConsole.WriteLine("  -y, --yes      Onay sormadan kurar.");
        AnsiConsole.WriteLine("  --no-restart   Güncelleme sonrası otomatik yeniden başlatmayı atlar.");
    }
}
