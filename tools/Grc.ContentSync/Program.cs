using Grc.ContentSync;
using Grc.ContentSync.Loaders;

// grc-content: keeps the authoritative sources library current.
//   sync [--only <source-id>]       fetch upstream text, write new versions where it changed
//   validate                        check manifests, packs and every citations.json
//   release --version <yyyy.mm.n>   build dist/grc-content-<version>.zip for the product
// sync also refreshes bundled crosswalks (crosswalks/*/crosswalk.yaml); --only takes a crosswalk id too,
// and --only <crosswalk> --file <xlsx> loads the publisher's workbook from disk when their site is down.
// Options: --root <repo folder> (default: nearest folder above that has sources/)

var argList = args.ToList();
string? Opt(string name)
{
    var i = argList.IndexOf(name);
    return i >= 0 && i + 1 < argList.Count ? argList[i + 1] : null;
}

var root = Opt("--root") ?? FindRoot(Directory.GetCurrentDirectory());
if (root is null)
{
    Console.Error.WriteLine("Could not find the content repo (a folder with sources/). Pass --root.");
    return 2;
}
var repo = new ContentRepo(root);

switch (argList.FirstOrDefault())
{
    case "sync":
    {
        using var http = new HttpFetcher();
        var syncer = new Syncer(repo, type => type switch
        {
            "oscal" => new OscalLoader(http),
            "ecfr" => new EcfrLoader(http),
            "manual" => new ManualLoader(repo.SourcesDir, http),
            "fedramp-rules" => new FedrampRulesLoader(http),
            "eurlex" => new EurLexLoader(http, repo.SourcesDir),
            "cprt" => new CprtLoader(http),
            "uk-legislation" => new UkLegislationLoader(http),
            "uscode" => new UsCodeLoader(http),
            _ => null,
        }, Console.Out, type => type switch
        {
            "olir-xlsx" => new OlirXlsxLoader(http, Opt("--file")),
            "fedramp-ksi" => new FedrampKsiCrosswalkLoader(http),
            _ => null,
        });
        if (Opt("--file") is not null && Opt("--only") is null)
        {
            Console.Error.WriteLine("--file needs --only <crosswalk id>.");
            return 2;
        }
        var (changed, failed, summary) = await syncer.RunAsync(Opt("--only"));
        File.WriteAllText(Path.Combine(repo.Root, "sync-summary.md"), summary.Length > 0 ? summary : "No upstream changes.\n");
        Console.WriteLine($"Done: {changed} source(s) changed, {failed} failed.");
        return failed > 0 ? 1 : 0;
    }
    case "validate":
    {
        var errors = Validator.Run(repo);
        foreach (var e in errors) Console.Error.WriteLine(e);
        Console.WriteLine(errors.Count == 0 ? "Library is valid." : $"{errors.Count} problem(s) found.");
        return errors.Count == 0 ? 0 : 1;
    }
    case "release":
    {
        var version = Opt("--version");
        if (version is null) { Console.Error.WriteLine("release needs --version, e.g. 2026.12.0"); return 2; }
        var errors = Validator.Run(repo);
        if (errors.Count > 0)
        {
            foreach (var e in errors) Console.Error.WriteLine(e);
            return 1;
        }
        Console.WriteLine(ReleaseBuilder.Build(repo, version, Path.Combine(repo.Root, "dist")));
        return 0;
    }
    default:
        Console.WriteLine("Usage: grc-content sync [--only <id>] | validate | release --version <yyyy.mm.n> [--root <dir>]");
        return 2;
}

static string? FindRoot(string start)
{
    for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
        if (Directory.Exists(Path.Combine(dir.FullName, "sources"))) return dir.FullName;
    return null;
}
