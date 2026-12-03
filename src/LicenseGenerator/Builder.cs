using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

using LicenseGenerator;

using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.ProjectModel;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

using TomsToolbox.Essentials;

using static Constants;

[SuppressMessage("Microsoft.Design", "CA2007:Do not directly await a Task", Justification = "CUI")]
internal sealed class Builder : IDisposable
{
    private static readonly DelegateEqualityComparer<ProjectItem> ItemIncludeComparer = new(item => item?.EvaluatedInclude.ToUpperInvariant());
    private static readonly string Delimiter = new('-', 80);

    private readonly string _outputPath;
    private readonly bool _recursive;
    private readonly bool _offline;
    private readonly bool _verbose;
    private readonly string _solutionDirectory;
    private readonly Regex? _excludeRegex;
    private readonly ProjectCollection _projectCollection = new();
    private readonly string _solutionFile;

    public Builder(FileInfo input, string output, string? exclude, bool recursive, bool offline, bool verbose)
    {
        _outputPath = output;
        _recursive = recursive;
        _offline = offline;
        _verbose = verbose;
        _solutionDirectory = input.DirectoryName ?? ".";
        _excludeRegex = string.IsNullOrEmpty(exclude) ? null : new Regex(exclude, RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        if (string.IsNullOrEmpty(Path.GetDirectoryName(_outputPath)))
        {
            _outputPath = Path.Combine(_solutionDirectory, _outputPath);
        }

        _solutionFile = input.FullName;
    }

    public async Task<int> Build()
    {
        Output.WriteLine($"Solution: '{_solutionFile}'");
        Output.WriteLine();

        var solution = SolutionFile.Parse(_solutionFile);

        var allProjects = LoadProjects(solution)
            .ExceptNullItems()
            .ToArray();

        Output.WriteLine();

        var includedProjects = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var project in allProjects)
        {
            if (!ShouldInclude(project, includedProjects))
                continue;

            Output.WriteLine($"Include: {project.ProjectReference.RelativePath}");

            AddProject(project, allProjects, ref includedProjects);
        }

        if (includedProjects.Count == 0)
        {
            Output.WriteError("No projects to include, filter not generated");
            return 1;
        }

        Output.WriteLine();

        var packages = await LoadPackages(includedProjects);

        Output.WriteLine();
        Output.WriteLine($"Create: '{_outputPath}'");

        using var httpClient = new HttpClient();
        var content = await CreateLicenseFile(packages, httpClient);

        await File.WriteAllTextAsync(_outputPath, content);

        return 0;
    }

    private async Task<ICollection<PackageArchiveReader>> LoadPackages(IReadOnlyDictionary<string, ProjectInfo> includedProjects)
    {
        var settings = Settings.LoadDefaultSettings(_solutionDirectory);
        var globalPackagesFolder = SettingsUtility.GetGlobalPackagesFolder(settings);
        var packageSourceProvider = new PackageSourceProvider(settings);
        var sourceRepositoryProvider = new SourceRepositoryProvider(packageSourceProvider, Repository.Provider.GetCoreV3());
        var repositories = sourceRepositoryProvider.GetRepositories().ToArray();

        using var cacheContext = new SourceCacheContext();
        var downloadContext = new PackageDownloadContext(cacheContext);

        var resolvedPackages = new Dictionary<string, PackageArchiveReader>(StringComparer.OrdinalIgnoreCase);
        var verboseSkippedIdentityHash = new HashSet<string>();

        foreach (var project in includedProjects.Values)
        {
            var frameworkSpecificProjects = project.GetFrameworkSpecificProjects().ToArray();

            foreach (var frameworkSpecificProject in frameworkSpecificProjects)
            {
                foreach (var packageIdentity in GetPackageIdentities(frameworkSpecificProject, verboseSkippedIdentityHash))
                {
                    await LoadPackage(frameworkSpecificProject, packageIdentity, repositories, downloadContext, resolvedPackages, globalPackagesFolder);
                }
            }
        }

        if (_verbose && verboseSkippedIdentityHash.Count > 0)
        {
            Output.WriteLine();
            Output.WriteLine("Not processed because PrivateAssets or ExcludeAssets (runtime).");
            foreach (var verboseSkippedIdentity in verboseSkippedIdentityHash.Order()) 
            {
                Output.WriteLine($" '{verboseSkippedIdentity}'");
            }
        }

        return resolvedPackages.Values;
    }

    private static IEnumerable<PackageIdentity> GetPackageIdentities(FrameworkSpecificProject frameworkSpecific, HashSet<string> skippedIdentityHash)
    {
        var project = frameworkSpecific.Project;

        var useCentralPackageManagement = project.GetProperty("ManagePackageVersionsCentrally").IsTrue();

        var versionMap = useCentralPackageManagement
            ? project
                .GetItems("PackageVersion")
                .Distinct(ItemIncludeComparer)
                .ToDictionary(item => item.EvaluatedInclude, item => item)
            : null;

        foreach (var packageReference in project.AllEvaluatedItems.Where(item => item.ItemType == "PackageReference"))
        {
            var identity = packageReference.EvaluatedInclude;

            var pa = packageReference.GetMetadata("PrivateAssets");
            if ( pa != null)
            {
                skippedIdentityHash.Add(identity);
                continue;
            }

            if (packageReference.GetMetadata("ExcludeAssets")?.EvaluatedValue.Contains("runtime", StringComparison.OrdinalIgnoreCase) == true)
            {
                skippedIdentityHash.Add(identity);
                continue;
            }

            var versionMetadata = !useCentralPackageManagement
                ? packageReference.GetMetadata("Version")
                : packageReference.GetMetadata("VersionOverride")
                    ?? versionMap?.GetValueOrDefault(identity)?.GetMetadata("Version");

            var version = versionMetadata?.EvaluatedValue;

            if (string.IsNullOrEmpty(version))
                continue;

            yield return GetPackageIdentity(frameworkSpecific, identity, version);
        }
    }

    private static PackageIdentity GetPackageIdentity(FrameworkSpecificProject project, string identity, string? version = null)
    {
        var nugetVersion = GetPackageVersion(project, identity, version);

        var packageIdentity = new PackageIdentity(identity, nugetVersion);

        return packageIdentity;
    }

    private static NuGetVersion GetPackageVersion(FrameworkSpecificProject project, string identity, string? version = null)
    {
        if (NuGetVersion.TryParse(version, out var nugetVersion))
            return nugetVersion;

        // version is not a simple version string, but maybe a version range like "[1.0-2.0)" or "1.0.*"
        // => try to read the restored version from the lock file
        try
        {
            var lockFile = project.LockFile;
            nugetVersion = lockFile.Libraries.Single(library => library.Name == identity).Version;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Unable to find unique version of package {identity}, restoring nuget packages first may fix this.", ex);
        }

        return nugetVersion;
    }

    private static NuGetFramework ToPlatformVersionIndependent(NuGetFramework framework)
    {
        return new NuGetFramework(framework.Framework, framework.Version, framework.Platform, new Version());
    }

    private static NuGetFramework? GetNearestFramework(ICollection<NuGetFramework> items, NuGetFramework framework)
    {
        return NuGetFrameworkUtility.GetNearest(items, framework, item => item)
               // also match "net6.0-windows7.0" and "net6.0-windows"
               ?? NuGetFrameworkUtility.GetNearest(items, ToPlatformVersionIndependent(framework), ToPlatformVersionIndependent);
    }

    private static T? GetNearestFramework<T>(ICollection<T> items, NuGetFramework framework)
        where T : class, IFrameworkSpecific
    {
        return NuGetFrameworkUtility.GetNearest(items, framework)
               // also match "net6.0-windows7.0" and "net6.0-windows"
               ?? NuGetFrameworkUtility.GetNearest(items, ToPlatformVersionIndependent(framework), item => ToPlatformVersionIndependent(item.TargetFramework));
    }

    private async Task LoadPackage(FrameworkSpecificProject project, PackageIdentity packageIdentity, ICollection<SourceRepository> repositories, PackageDownloadContext context, IDictionary<string, PackageArchiveReader> resolvedPackages, string globalPackagesFolder)
    {
        var lastExceptions = new List<string>();

        if (resolvedPackages.TryGetValue(packageIdentity.Id, out var existingPackage) && existingPackage.GetIdentity().Version >= packageIdentity.Version)
        {
            return;
        }

        Output.WriteLine($"Load: {packageIdentity}");

        foreach (var repository in repositories)
        {
            var downloadResult = await GetDownloadResultAsync(packageIdentity, context, globalPackagesFolder, repository, lastExceptions);

            if (downloadResult!.Status != DownloadResourceResultStatus.Available)
                continue;  // Try next repo

            var packageStream = downloadResult.PackageStream!;
            packageStream.Position = 0;

            var package = new PackageArchiveReader(packageStream);

            resolvedPackages[packageIdentity.Id] = package;

            await using var nuspec = package.GetNuspec();

            bool ShouldScanDependencies()
            {
                // Don't scan packages with pseudo-references, they don't get physically included.
                if (string.Equals(packageIdentity.Id, "NETStandard.Library", StringComparison.OrdinalIgnoreCase))
                    return false;

                if (_recursive)
                    return true;

                if (!string.IsNullOrEmpty(new NuspecReader(nuspec).GetProjectUrl()))
                    return false;

                Output.WriteLine($"  - No project url found in {packageIdentity}, scanning dependencies");
                return true;

            }

            if (!ShouldScanDependencies())
                return;

            var packageDependencies = package.GetPackageDependencies()?.ToArray();
            if (packageDependencies is null)
                return;

            var bestMatching = GetNearestFramework(packageDependencies, project.TargetFramework);
            var dependencies = bestMatching?.Packages
                               ?? packageDependencies.SelectMany(item => item.Packages).Distinct();

            foreach (var dependency in dependencies)
            {
                try
                {
                    var identity = GetPackageIdentity(project, dependency.Id);
                    await LoadPackage(project, identity, repositories, context, resolvedPackages, globalPackagesFolder);
                }
                catch (InvalidOperationException)
                {
                    // Ignore dependencies that can't be loaded.
                }
            }
            return;
        }

        throw new InvalidOperationException($"Package {packageIdentity} not found in any of the configured repositories: {string.Join(", ", lastExceptions)}");
    }

    private async Task<DownloadResourceResult?> GetDownloadResultAsync(PackageIdentity packageIdentity, PackageDownloadContext context, string globalPackagesFolder, SourceRepository repository, List<string> lastExceptions)
    {
        try
        {
            if (_offline)
            {
                return GlobalPackagesFolderUtility.GetPackage(packageIdentity, globalPackagesFolder);
            }

            var downloadResource = await repository.GetResourceAsync<DownloadResource>();
            return await downloadResource!.GetDownloadResourceResultAsync(packageIdentity, context, globalPackagesFolder, NullLogger.Instance, CancellationToken.None);
        }
        catch (NuGetProtocolException ex)
        {
            lastExceptions.Add(ex.Message);
            return new DownloadResourceResult(DownloadResourceResultStatus.NotFound);
        }
    }

#pragma warning disable CA1305
    private async Task<string> CreateLicenseFile(IEnumerable<PackageArchiveReader> packages, HttpClient httpClient)
    {
        var content = new StringBuilder("This product bundles the following components under the described licenses:\r\n\r\n");

        foreach (var package in packages.OrderBy(p => p.GetIdentity().Id))
        {
            await using var nuspec = package.GetNuspec();

            var spec = new NuspecReader(nuspec);

            var packageId = spec.GetId();

            var projectUrl = spec.GetProjectUrl();

            if (_excludeRegex?.IsMatch(packageId) == true)
            {
                Output.WriteLine($"Skip {packageId}: Excluded");
                continue;
            }

            content.AppendLine(Delimiter)
                .AppendLine()
                .AppendLine(spec.GetTitle().NullWhenEmpty() ?? packageId)
                .AppendLine()
                .AppendLine($"Id:        {packageId}")
                .AppendLine($"Version:   {spec.GetVersion()}")
                .AppendLine($"Project:   {projectUrl}")
                .AppendLine($"Copyright: {spec.GetCopyright()}");

            //var description = spec.GetDescription();
            //if (!string.IsNullOrEmpty(description))
            //{
            //    content
            //        .AppendLine(description.FormatNewline()) // to uniform the NewLine 
            //        .AppendLine();
            //}

            var authors = spec.GetAuthors();
            if (!string.IsNullOrEmpty(authors))
            {
                content.AppendLine($"Authors:   {authors}");
            }

            const string? licensePrefix = "License:   ";

            var licenseMetadata = spec.GetLicenseMetadata();

            try
            {
                if (licenseMetadata != null)
                {
                    if (licenseMetadata.Type == LicenseType.Expression)
                    {
                        content.AppendLine($"{licensePrefix}{licenseMetadata.LicenseExpression}");
                    }
                    else
                    {
                        var license = licenseMetadata.License;
                        var file = await package.GetEntry(license).OpenAsync();
                        using var stream = new StreamReader(file);
                        var licenseText = await stream.ReadToEndAsync();
                        if (licenseText.IsMitLicenseText())
                        {
                            content.AppendLine($"{licensePrefix}{MitLicenseExpression}");
                        }
                        else if (licenseText.IsApache2LicenseText())
                        {
                            content.AppendLine(ApacheLicenseExpression);
                        }
                        else
                        {
                            content.AppendLine("License:");
                            content.AppendLine(licenseText.FormatLicenseText());
                        }
                    }
                }
                else
                {
                    var licenseUrl = spec.GetLicenseUrl();
                    if (licenseUrl.IsApache2LicenseUrl())
                    {
                        content.AppendLine($"{licensePrefix}{ApacheLicenseExpression}");
                    }
                    else if (licenseUrl.IsMicrosoftNetLibrary())
                    {
                        content.AppendLine(MicrosoftNetLibraryLicenseExpression);
                    }
                    else
                    {
                        var licenseText = await DownloadLicense(licenseUrl, httpClient);

                        if (licenseText.IsApache2LicenseText())
                        {
                            content.AppendLine($"{licensePrefix}{ApacheLicenseExpression} ({licenseUrl}) ");
                        }
                        else
                            if (licenseText.IsMitLicenseText())
                            {
                                content.AppendLine($"{licensePrefix}{MitLicenseExpression} ({licenseUrl}) ");
                            }
                            else
                            {
                                content.AppendLine($"{licensePrefix}{licenseUrl ?? "UNKNOWN"}");

                                if (!licenseText.Contains("<html>", StringComparison.OrdinalIgnoreCase))
                                {
                                    content.AppendLine(licenseText.FormatLicenseText());
                                }
                            }
                    }
                }
            }
            catch
            {
                Output.WriteError($"Error loading license metadata for package {packageId}");
                throw;
            }

            content.AppendLine();
        }

        return content.ToString();
    }
#pragma warning restore CA1305

    private void AddProject(ProjectInfo projectInfo, IReadOnlyList<ProjectInfo> allProjects, ref Dictionary<string, ProjectInfo> includedProjects, int level = 0)
    {
        if (includedProjects.ContainsKey(projectInfo.ProjectReference.RelativePath))
            return;

        includedProjects.Add(projectInfo.ProjectReference.RelativePath, projectInfo);

        if (level > 0)
        {
            Output.WriteLine($"{new string(' ', 2 * level)}- {projectInfo.ProjectReference.RelativePath}");
        }

        ProjectInfo? FindProject(string referencePath)
        {
            var fullPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(projectInfo.ProjectReference.AbsolutePath) ?? ".", referencePath));

            return allProjects.FirstOrDefault(project => string.Equals(project.ProjectReference.AbsolutePath, fullPath, StringComparison.OrdinalIgnoreCase));
        }

        var projectReferences = projectInfo.Project
            .GetItems("ProjectReference")
            .Select(item => item.EvaluatedInclude)
            .Select(FindProject)
            .ExceptNullItems()
            .ToArray();

        foreach (var reference in projectReferences)
        {
            AddProject(reference, allProjects, ref includedProjects, level + 1);
        }
    }

    private static bool ShouldInclude(ProjectInfo projectInfo, IReadOnlyDictionary<string, ProjectInfo> includedProjects)
    {
        if (includedProjects.ContainsKey(projectInfo.ProjectReference.RelativePath))
            return false;

        var project = projectInfo.Project;

        var property = project.GetProperty(IsDeploymentTarget);

        return bool.TryParse(property?.EvaluatedValue, out var include) && include;
    }

    private IEnumerable<ProjectInfo?> LoadProjects(SolutionFile solution)
    {
        foreach (var projectReference in solution.ProjectsInOrder)
        {
            if (projectReference.ProjectType == SolutionProjectType.SolutionFolder)
                continue;

            var projectInfo = default(ProjectInfo);

            try
            {
                Output.WriteLine($"Load: {projectReference.RelativePath}");

                var project = new Project(projectReference.AbsolutePath);

                projectInfo = new ProjectInfo(projectReference, project, GetTargetFrameworks(project), _projectCollection);
            }
#pragma warning disable CA1031
            catch(Exception ex)
            {
                Output.WriteWarning($"Loading failed: {ex.Message}");
            }
#pragma warning restore CA1031

            yield return projectInfo;
        }
    }

    private static NuGetFramework[] GetTargetFrameworks(Project project)
    {
        var frameworkNames = (project.GetProperty("TargetFrameworks") ?? project.GetProperty("TargetFramework"))
            ?.EvaluatedValue
            .Split(';')
            .Select(value => value.Trim());

        var frameworks = frameworkNames?
            .Select(NuGetFramework.Parse)
            .Distinct()
            .ToArray();

        return frameworks ?? new[] { NuGetFramework.AnyFramework };
    }

    private sealed record ProjectInfo(ProjectInSolution ProjectReference, Project Project, NuGetFramework[] TargetFrameworks, ProjectCollection ProjectCollection)
    {
        public IEnumerable<FrameworkSpecificProject> GetFrameworkSpecificProjects()
        {
            return TargetFrameworks.Select(GetProjectInFramework);
        }

        private FrameworkSpecificProject GetProjectInFramework(NuGetFramework targetFramework)
        {
            if (TargetFrameworks.Length <= 1)
                return new FrameworkSpecificProject(Project, TargetFrameworks.FirstOrDefault() ?? NuGetFramework.AnyFramework);

            var bestMatching = GetNearestFramework(TargetFrameworks, targetFramework);
            if (bestMatching == null)
                return new FrameworkSpecificProject(Project, TargetFrameworks.FirstOrDefault() ?? NuGetFramework.AnyFramework);

            var properties = new Dictionary<string, string>
            {
                { "TargetFramework", targetFramework.GetShortFolderName() }
            };

            return new FrameworkSpecificProject(ProjectCollection.LoadProject(ProjectReference.AbsolutePath, properties, null), bestMatching);
        }
    }

    private sealed record FrameworkSpecificProject(Project Project, NuGetFramework TargetFramework)
    {
        private LockFile? _lockFile;

        public LockFile LockFile => _lockFile ??= LockFileUtilities.GetLockFile(Project.GetPropertyValue("ProjectAssetsFile"), NullLogger.Instance);
    }

    private static async Task<string> DownloadLicense(string? url, HttpClient httpClient)
    {
        if(string.IsNullOrEmpty(url))
        {
            return string.Empty;
        }

        try
        {
            using var stream = new StreamReader(await httpClient.GetStreamAsync(new Uri(url)));

            return await stream.ReadToEndAsync();
        }
#pragma warning disable CA1031
        catch
        {
            return string.Empty;
        }
#pragma warning restore CA1031
    }

    public void Dispose()
    {
        _projectCollection.Dispose();
    }
}
