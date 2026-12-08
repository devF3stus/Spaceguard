using System;
using System.IO;
using System.Text;

namespace SpaceGuard.PerfBench;

public sealed record FixtureLayout(
    string Root,
    string DevProjectsRoot,
    string CategoriesRoot,
    string DuplicatesRoot,
    string DeepTreeRoot);

public static class FixtureBuilder
{
    private const string ManifestVersion = "SpaceGuardPerfFixture_v1_Seed42";
    private static readonly DateTime FixedUtc = new(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    public static FixtureLayout EnsureFixture(string? overrideRoot = null)
    {
        string root = string.IsNullOrWhiteSpace(overrideRoot)
            ? Path.Combine(Path.GetTempPath(), "SpaceGuardPerfFixture_v1")
            : Path.GetFullPath(overrideRoot);

        string manifestPath = Path.Combine(root, ".manifest");
        var layout = new FixtureLayout(
            root,
            Path.Combine(root, "dev-projects"),
            Path.Combine(root, "categories"),
            Path.Combine(root, "duplicates"),
            Path.Combine(root, "deep-tree"));

        if (File.Exists(manifestPath) && File.ReadAllText(manifestPath).Trim() == ManifestVersion)
            return layout;

        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);

        Directory.CreateDirectory(root);
        var rng = new Random(42);

        BuildDevProjects(layout.DevProjectsRoot, rng);
        BuildCategoriesCorpus(layout.CategoriesRoot, rng);
        BuildDuplicatesCorpus(layout.DuplicatesRoot, rng);
        BuildDeepTree(layout.DeepTreeRoot, rng);

        File.WriteAllText(manifestPath, ManifestVersion);
        File.SetLastWriteTimeUtc(manifestPath, FixedUtc);
        return layout;
    }

    private static void BuildDevProjects(string devRoot, Random rng)
    {
        Directory.CreateDirectory(devRoot);

        for (int i = 0; i < 25; i++)
        {
            int kind = i % 4;
            string projDir = Path.Combine(devRoot, $"project-{i:00}");
            Directory.CreateDirectory(projDir);

            if (kind == 0)
            {
                WriteText(Path.Combine(projDir, "package.json"), $"{{\"name\":\"proj-{i}\",\"version\":\"1.0.0\"}}");
                if (i % 8 != 0)
                    WriteText(Path.Combine(projDir, "package-lock.json"), "{\"lockfileVersion\":3}");

                string nm = Path.Combine(projDir, "node_modules");
                for (int pkg = 0; pkg < 16; pkg++)
                {
                    string pkgDir = Path.Combine(nm, $"pkg-{pkg:00}");
                    Directory.CreateDirectory(pkgDir);
                    for (int f = 0; f < 10; f++)
                        WriteDeterministicBytes(Path.Combine(pkgDir, $"mod-{f}.js"), rng, 512 + (f * 137));
                }

                string nextDir = Path.Combine(projDir, ".next");
                Directory.CreateDirectory(nextDir);
                for (int f = 0; f < 25; f++)
                    WriteDeterministicBytes(Path.Combine(nextDir, $"chunk-{f}.js"), rng, 1024 + f * 64);

                SetTreeTimestampUtc(nm, FixedUtc);
                SetTreeTimestampUtc(nextDir, FixedUtc);
            }
            else if (kind == 1)
            {
                WriteText(Path.Combine(projDir, $"Proj{i}.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
                WriteText(Path.Combine(projDir, "packages.lock.json"), "{}");
                foreach (string art in new[] { "bin", "obj" })
                {
                    string artDir = Path.Combine(projDir, art, "Debug", "net8.0");
                    Directory.CreateDirectory(artDir);
                    for (int f = 0; f < 40; f++)
                        WriteDeterministicBytes(Path.Combine(artDir, $"assembly-{f}.dll"), rng, 2048 + f * 91);
                    SetTreeTimestampUtc(Path.Combine(projDir, art), FixedUtc);
                }
            }
            else if (kind == 2)
            {
                WriteText(Path.Combine(projDir, "Cargo.toml"), $"[package]\nname = \"crate_{i}\"\nversion = \"0.1.0\"\n");
                WriteText(Path.Combine(projDir, "Cargo.lock"), "# lock");
                string target = Path.Combine(projDir, "target", "debug");
                Directory.CreateDirectory(target);
                for (int f = 0; f < 60; f++)
                    WriteDeterministicBytes(Path.Combine(target, $"dep-{f}.rlib"), rng, 1536 + f * 47);
                SetTreeTimestampUtc(Path.Combine(projDir, "target"), FixedUtc);
            }
            else
            {
                WriteText(Path.Combine(projDir, "pyproject.toml"), $"[project]\nname = \"py_{i}\"\n");
                WriteText(Path.Combine(projDir, "poetry.lock"), "# lock");
                string venv = Path.Combine(projDir, ".venv", "Lib", "site-packages");
                Directory.CreateDirectory(venv);
                for (int f = 0; f < 65; f++)
                    WriteDeterministicBytes(Path.Combine(venv, $"lib-{f}.py"), rng, 768 + f * 53);

                string pycache = Path.Combine(projDir, "__pycache__");
                Directory.CreateDirectory(pycache);
                for (int f = 0; f < 25; f++)
                    WriteDeterministicBytes(Path.Combine(pycache, $"m-{f}.pyc"), rng, 640 + f * 29);

                SetTreeTimestampUtc(Path.Combine(projDir, ".venv"), FixedUtc);
                SetTreeTimestampUtc(pycache, FixedUtc);
            }

            string srcSub = Path.Combine(projDir, "src");
            Directory.CreateDirectory(srcSub);
            WriteText(Path.Combine(srcSub, "index.txt"), $"source for {i}");
            Directory.SetLastWriteTimeUtc(projDir, FixedUtc);
        }
    }

    private static void BuildCategoriesCorpus(string catRoot, Random rng)
    {
        Directory.CreateDirectory(catRoot);

        string[] subSpecs =
        {
            "Photos|.jpg|.png",
            "Videos|.mp4|.mkv",
            "Audio|.mp3|.wav",
            "Documents|.pdf|.txt|.cs",
            "Downloads|.exe|.msi|.zip",
            "Temp|.tmp|.log",
            "Other|.dat|.bin"
        };

        foreach (string spec in subSpecs)
        {
            string[] parts = spec.Split('|');
            string folder = Path.Combine(catRoot, parts[0]);
            for (int d = 0; d < 10; d++)
            {
                string sub = Path.Combine(folder, $"bucket-{d:00}");
                Directory.CreateDirectory(sub);
                for (int f = 0; f < 22; f++)
                {
                    string ext = parts[1 + (f % (parts.Length - 1))];
                    WriteDeterministicBytes(Path.Combine(sub, $"item-{d:00}-{f:00}{ext}"), rng, 700 + (f * 113));
                }
            }
        }
    }

    private static void BuildDuplicatesCorpus(string dupRoot, Random rng)
    {
        Directory.CreateDirectory(dupRoot);

        // 40 exact duplicate groups (2-4 copies each, 16KB-192KB)
        for (int g = 0; g < 40; g++)
        {
            int size = 16_384 + (g % 6) * 32_768;
            byte[] payload = new byte[size];
            rng.NextBytes(payload);
            int copies = 2 + (g % 3); // 2, 3, or 4 copies
            bool isPhoto = g % 3 == 0;
            string ext = isPhoto ? ".jpg" : ".bin";

            for (int c = 0; c < copies; c++)
            {
                string dir = Path.Combine(dupRoot, $"copies-{c}");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, $"dup-{g:00}{ext}");
                File.WriteAllBytes(file, payload);
                File.SetLastWriteTimeUtc(file, FixedUtc.AddMinutes(c));
            }
        }

        // 10 pairs with matching size (192 KB) and matching 64 KB head + 64 KB tail, different middle
        byte[] sharedHead = new byte[65_536];
        byte[] sharedTail = new byte[65_536];
        rng.NextBytes(sharedHead);
        rng.NextBytes(sharedTail);

        string partialDir = Path.Combine(dupRoot, "partial-collision-unique");
        Directory.CreateDirectory(partialDir);
        for (int i = 0; i < 20; i++)
        {
            byte[] data = new byte[196_608];
            Buffer.BlockCopy(sharedHead, 0, data, 0, 65_536);
            rng.NextBytes(data.AsSpan(65_536, 65_536));
            Buffer.BlockCopy(sharedTail, 0, data, 131_072, 65_536);
            string file = Path.Combine(partialDir, $"almost-same-{i:00}.dat");
            File.WriteAllBytes(file, data);
            File.SetLastWriteTimeUtc(file, FixedUtc);
        }

        // 20 size-collision unique files (matching size, different head)
        string sizeDir = Path.Combine(dupRoot, "size-collision-unique");
        Directory.CreateDirectory(sizeDir);
        for (int i = 0; i < 20; i++)
        {
            WriteDeterministicBytes(Path.Combine(sizeDir, $"same-size-{i:00}.dat"), rng, 80_000);
        }
    }

    private static void BuildDeepTree(string deepRoot, Random rng)
    {
        Directory.CreateDirectory(deepRoot);
        for (int branch = 0; branch < 15; branch++)
        {
            string cur = Path.Combine(deepRoot, $"branch-{branch:00}");
            for (int depth = 0; depth < 10; depth++)
            {
                cur = Path.Combine(cur, $"lvl-{depth}");
                Directory.CreateDirectory(cur);
                for (int f = 0; f < 7; f++)
                {
                    WriteDeterministicBytes(Path.Combine(cur, $"leaf-{f}.dat"), rng, 512 + ((branch + depth + f) * 193));
                }
            }
        }
    }

    private static void WriteText(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, Encoding.UTF8);
        File.SetLastWriteTimeUtc(path, FixedUtc);
    }

    private static void WriteDeterministicBytes(string path, Random rng, int length)
    {
        byte[] data = new byte[length];
        rng.NextBytes(data);
        File.WriteAllBytes(path, data);
        File.SetLastWriteTimeUtc(path, FixedUtc);
    }

    private static void SetTreeTimestampUtc(string dirPath, DateTime utc)
    {
        foreach (string sub in Directory.EnumerateDirectories(dirPath, "*", SearchOption.AllDirectories))
            Directory.SetLastWriteTimeUtc(sub, utc);
        Directory.SetLastWriteTimeUtc(dirPath, utc);
    }
}
