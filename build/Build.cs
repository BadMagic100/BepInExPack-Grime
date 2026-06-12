using Fallout.Common;
using Fallout.Common.CI.GitHubActions;
using Fallout.Common.IO;
using Fallout.Common.Tooling;
using Octokit;
using Serilog;
using System.Collections.Generic;
using System.IO;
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

    [Parameter("GitHub token for publishing releases"), Secret]
    readonly string GitHubToken;
    [Parameter("Thunderstore token for publishing releases"), Secret]
    readonly string ThunderstoreToken;

    [Parameter("Artifact path for publishing releases")]
    readonly AbsolutePath ArtifactDir;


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

            // apply non-default bepinex config
            (RootDirectory / "static-content" / "BepInEx.cfg").CopyToDirectory(BuildAssets / "BepInEx" / "config");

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

    Target Publish => _ => _
        .Requires(() => GitHubToken)
        .Requires(() => ArtifactDir)
        .Executes(async () =>
        {
            Assert.DirectoryExists(ArtifactDir);
            IReadOnlyCollection<AbsolutePath> possibleArtifacts = ArtifactDir.GlobFiles("*.zip");
            Assert.Count(possibleArtifacts, 1);
            AbsolutePath artifactPath = possibleArtifacts.First();

            bool isDryrun = GitHubActions.Instance == null;
            if (isDryrun)
            {
                Log.Information("Running outside GitHub Actions, running in dryrun mode");
            }

            string tag;
            if (isDryrun)
            {
                tag = "refs/tags/v0.0.0"[10..];
            }
            else
            {
                Assert.True(GitHubActions.Instance.Ref.StartsWith("refs/tags/"), "Publish task may only be run on tag pushes");
                tag = GitHubActions.Instance.Ref[10..];
            }

            GitHubClient client = new(ProductHeader)
            {
                Credentials = new Credentials(GitHubToken)
            };

            Log.Information("Publishing {path} to Thunderstore", artifactPath);
            if (!isDryrun)
            {
                Tcli($"publish --file {artifactPath} --token {ThunderstoreToken}");
            }
            Log.Information("Publishing {path} to GitHub at {tag}", artifactPath, tag);
            if (!isDryrun)
            {
                if (GitHubActions.Instance.Repository.Split('/') is not [string owner, string repo])
                {
                    Assert.Fail("Could not extract owner and repo");
                    return;
                }
                Release release = await client.Repository.Release.Create(owner, repo, new NewRelease(tag)
                {
                    GenerateReleaseNotes = true,
                    Draft = true
                });
                using FileStream fs = artifactPath.ToFileInfo().OpenRead();
                await client.Repository.Release.UploadAsset(release, new ReleaseAssetUpload()
                {
                    FileName = artifactPath.Name,
                    ContentType = "application/zip",
                    RawData = fs,
                });
                await client.Repository.Release.Edit(owner, repo, release.Id, new ReleaseUpdate()
                {
                    Draft = false,
                    MakeLatest = MakeLatestQualifier.True,
                });
            }
        });
}
