using Fallout.Common;
using Fallout.Common.IO;
using Fallout.Common.Tooling;
using Octokit;
using Serilog;
using System.Linq;
using System.Net.Http;

partial class Build : FalloutBuild
{
    readonly ProductHeaderValue ProductHeader = new("BepInExPack-Silksong-Build");

    readonly AbsolutePath ObjDir = RootDirectory / "obj";
    readonly AbsolutePath BuildStaging = RootDirectory / "obj" / "staging";
    readonly AbsolutePath BuildAssets = RootDirectory / "obj" / "assets";

    readonly AbsolutePath BinDir = RootDirectory / "bin";

    [Parameter("The version of BepInEx to use (omitting the 'v' prefix)")]
    readonly string BepInExVersion;
    [Parameter("The version of GRIME preloader patcher to use (omitting the 'v' prefix)")]
    readonly string PreloaderVersion;

    [NuGetPackage(
        packageId: "minver-cli",
        packageExecutable: "minver.dll",
        Framework = "net10.0"
    )]
    readonly Tool MinVer;

    [NuGetPackage(
        packageId: "tcli",
        packageExecutable: "tcli.dll",
        Framework = "net7.0"
    )]
    readonly Tool Tcli;

    public static int Main() => Execute<Build>(x => x.Package);

    Target Clean => _ => _
        .Executes(() =>
        {
            ObjDir.CreateOrCleanDirectory();
            BinDir.CreateOrCleanDirectory();
        });

    Target Package => _ => _
        .After(Clean)
        .Executes(async () =>
        {
            ObjDir.CreateOrCleanDirectory();
            BinDir.CreateDirectory();

            HttpClient httpClient = new();
            GitHubClient client = new(ProductHeader);

            // most copying handled by tcli

            // fetch bepinex base
            Release bepinExRelease = await client.Repository.Release.Get("BepInEx", "BepInEx", "v" + BepInExVersion);
            ReleaseAsset bepInExAsset = bepinExRelease.Assets.First(a => a.Name == $"BepInEx_win_x64_{BepInExVersion}.zip");
            AbsolutePath bepinexAssetPath = BuildStaging / "bepinex.zip";
            Log.Information("Downloading asset {Url} to {TargetPath}", bepInExAsset.BrowserDownloadUrl, bepinexAssetPath);
            byte[] resp = await httpClient.GetByteArrayAsync(bepInExAsset.BrowserDownloadUrl);
            bepinexAssetPath.WriteAllBytes(resp);
            bepinexAssetPath.UncompressTo(BuildAssets);

            // override doorstop config with unstripped lib loading
            (RootDirectory / "static-content" / "doorstop_config.ini").CopyToDirectory(BuildAssets, ExistsPolicy.FileOverwrite);

            // fetch preloader patchers
            Release preloaderRelease = await client.Repository.Release.Get("BadMagic100", "GrimePreloadPatchers", "v" + PreloaderVersion);
            ReleaseAsset preloaderAsset = preloaderRelease.Assets.First(a => a.Name == "GrimePreloadPatchers.zip");
            AbsolutePath preloaderAssetPath = BuildStaging / "preload.zip";
            Log.Information("Downloading asset {Url} to {TargetPath}", preloaderAsset.BrowserDownloadUrl, preloaderAssetPath);
            resp = await httpClient.GetByteArrayAsync(preloaderAsset.BrowserDownloadUrl);
            preloaderAssetPath.WriteAllBytes(resp);
            preloaderAssetPath.UncompressTo(BuildAssets / "BepInEx" / "patchers");

            string version = MinVer("--tag-prefix v").StdToText().Split('-')[0];
            Log.Information("Packaging version {version}", version);
            Tcli($"build --package-version {version}");
        });
}
