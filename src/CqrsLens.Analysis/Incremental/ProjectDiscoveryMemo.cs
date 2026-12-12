using StatEntry = CqrsLens.Analyzer.AnalysisWorkspaceCache.StatEntry;

namespace CqrsLens;

/// <summary>
/// Reuses the previous scan's project evaluation when no project input changed (P6.2, docs/design/incremental-rescans.md).
/// <para>
/// An evaluation reads the project files the directory walk finds plus the MSBuild files and probes it records itself
/// (<see cref="MsBuildProjectLoader.EvaluationInputs"/>). It is reused only when (1) the scan's stat walk shows the same
/// project-level files (everything tracked except C# and markup sources) with the same identity, (2) every file it read has the same
/// length and write time, and (3) every build-file probe still finds the same file: a probed directory whose write time is unchanged
/// had no entry created, deleted or renamed, and a changed one is probed again. Inputs written within the last two seconds are
/// never trusted, so a write racing the evaluation cannot be missed. Callers get deep copies, because later phases set
/// <see cref="ProjectInfo.Layer"/>.
/// </para>
/// </summary>
internal static class ProjectDiscoveryMemo {
    private const long RecentTicks = 2 * TimeSpan.TicksPerSecond;
    private const int MaxRoots = 8;

    private sealed record FileInput(string Path, long Length, long MtimeTicks);
    private sealed record ProbeDirectory(string Path, long MtimeTicks, (string FileName, string? Found)[] Probes);
    private sealed record Snapshot(StatEntry[] ProjectStats, FileInput[] Files, ProbeDirectory[] Directories, List<ProjectInfo> Projects);

    private static readonly object Gate = new();
    private static readonly List<(string Root, Snapshot Snapshot)> Snapshots = new();
    private static long _reuseCount;

    /// <summary>How many loads reused a snapshot since the process started (diagnostics and tests).</summary>
    internal static long ReuseCount => Interlocked.Read(ref _reuseCount);

    /// <summary>Projects under <paramref name="root"/>. <paramref name="stats"/> is the scan's stat walk; null when the cache is off.</summary>
    internal static List<ProjectInfo> Load(string root, StatEntry[]? stats) {
        if (stats is null) return MsBuildProjectLoader.Load(root);
        var projectStats = stats.Where(s => IsProjectInput(s.FullPath)).ToArray();
        Snapshot? previous;
        lock (Gate) previous = Snapshots.FirstOrDefault(s => PathComparer.Ordinal.Equals(s.Root, root)).Snapshot;
        if (previous is not null && IsCurrent(previous, projectStats)) {
            Interlocked.Increment(ref _reuseCount);
            return previous.Projects.Select(Clone).ToList();
        }

        var inputs = new MsBuildProjectLoader.EvaluationInputs();
        var projects = MsBuildProjectLoader.Load(root, inputs);
        if (Capture(projectStats, inputs, projects) is { } snapshot) {
            lock (Gate) {
                Snapshots.RemoveAll(s => PathComparer.Ordinal.Equals(s.Root, root));
                if (Snapshots.Count >= MaxRoots) Snapshots.RemoveAt(0);
                Snapshots.Add((root, snapshot));
            }
        }
        return projects;
    }

    /// <summary>Drops every snapshot (tests).</summary>
    internal static void Clear() { lock (Gate) Snapshots.Clear(); }

    private static bool IsProjectInput(string path) {
        var ext = Path.GetExtension(path);
        return !ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".razor", StringComparison.OrdinalIgnoreCase) &&
               !ext.Equals(".cshtml", StringComparison.OrdinalIgnoreCase);
    }

    private static Snapshot? Capture(StatEntry[] projectStats, MsBuildProjectLoader.EvaluationInputs inputs, List<ProjectInfo> projects) {
        var now = DateTime.UtcNow.Ticks;
        var files = new List<FileInput>(inputs.Files.Count);
        foreach (var path in inputs.Files) {
            if (Stat(path) is not { } stat || now - stat.MtimeTicks < RecentTicks) return null;
            files.Add(stat);
        }
        var directories = new List<ProbeDirectory>();
        foreach (var group in inputs.Probes.GroupBy(p => p.Directory, PathComparer.Ordinal)) {
            var mtime = DirectoryMtime(group.Key);
            if (mtime is null || now - mtime.Value < RecentTicks) return null;
            directories.Add(new ProbeDirectory(group.Key, mtime.Value, group.Select(p => (p.FileName, p.Found)).ToArray()));
        }
        return new Snapshot(projectStats, files.ToArray(), directories.ToArray(), projects.Select(Clone).ToList());
    }

    private static bool IsCurrent(Snapshot snapshot, StatEntry[] projectStats) {
        if (!Analyzer.AnalysisWorkspaceCache.StatsMatch(projectStats, snapshot.ProjectStats, DateTime.UtcNow.Ticks)) return false;
        foreach (var file in snapshot.Files)
            if (Stat(file.Path) != file) return false;
        foreach (var directory in snapshot.Directories) {
            if (DirectoryMtime(directory.Path) == directory.MtimeTicks) continue;
            foreach (var (fileName, found) in directory.Probes)
                if (!string.Equals(MsBuildProjectLoader.FindBuildFile(directory.Path, fileName), found, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static FileInput? Stat(string path) {
        try {
            var info = new FileInfo(path);
            return info.Exists ? new FileInput(path, info.Length, info.LastWriteTimeUtc.Ticks) : null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) {
            return null;
        }
    }

    private static long? DirectoryMtime(string path) {
        try {
            var info = new DirectoryInfo(path);
            return info.Exists ? info.LastWriteTimeUtc.Ticks : null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) {
            return null;
        }
    }

    /// <summary>A deep copy of everything evaluation sets. ProjectDiscoveryMemoTests checks that every property is copied.</summary>
    internal static ProjectInfo Clone(ProjectInfo source) {
        var copy = new ProjectInfo {
            Name = source.Name, FilePath = source.FilePath, DirectoryPath = source.DirectoryPath, Layer = source.Layer,
            ImplicitUsings = source.ImplicitUsings, Sdk = source.Sdk, OutputType = source.OutputType, IsLegacyFormat = source.IsLegacyFormat,
            EnableDefaultCompileItems = source.EnableDefaultCompileItems, AssemblyName = source.AssemblyName, PackageId = source.PackageId,
        };
        copy.ProtobufItems.AddRange(source.ProtobufItems);
        copy.ReferenceIncludes.AddRange(source.ReferenceIncludes);
        copy.ReferenceNames.AddRange(source.ReferenceNames);
        copy.PackageReferences.AddRange(source.PackageReferences);
        copy.ProjectUsings.AddRange(source.ProjectUsings);
        copy.TargetFrameworks.AddRange(source.TargetFrameworks);
        copy.ConditionalReferences.AddRange(source.ConditionalReferences);
        copy.DefineConstants.AddRange(source.DefineConstants);
        copy.CompileIncludes.AddRange(source.CompileIncludes);
        copy.CompileRemoves.AddRange(source.CompileRemoves);
        return copy;
    }
}
