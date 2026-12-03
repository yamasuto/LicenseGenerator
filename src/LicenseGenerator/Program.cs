using Microsoft.Build.Locator;
using System.CommandLine;
using System.Reflection;
using System.Runtime.Loader;
using static Constants;

const string description = $"""
    A DotNet tool to create a license file AKA NOTICE.TXT for all referenced nuget packages.

    All projects containing a property `{IsDeploymentTarget}` set to `true` and their dependencies are included in the license file.

    You can mark individual projects by adding the `{IsDeploymentTarget}` property to the project file:

    - Include the project and all references:
        <{IsDeploymentTarget}>true</{IsDeploymentTarget}>

    You can include several projects by convention by adding conditional properties in the Directory.Build.targets file:

    - Include all executables:
        <{IsDeploymentTarget} Condition="'$({IsDeploymentTarget})'=='' AND '$(IsTestProject)'!='True' AND '$(OutputType)'=='Exe'">true</{IsDeploymentTarget}>

    - Include all projects ending with `Something`:
        <_IsSomeProject>$(MSBuildProjectName.ToUpperInvariant().EndsWith("SOMETHING"))</_IsSomeProject>
        <{IsDeploymentTarget} Condition="'$({IsDeploymentTarget})'=='' AND $(_IsSomeProject)">true</{IsDeploymentTarget}>
    """;

// RootCommand のコンストラクターで Description を指定する
var rootCommand = new RootCommand(description);

// Options
var inputOption = new Option<FileInfo>("--input", "-i")
{
    Description = """
        The path to the solution file to process.
        """,
    Required = true
};

var outputOption = new Option<string?>("--output", "-o")
{
    Description = """
        The name of the license file that is created.
        An existing file will be overwritten without confirmation.
        Default is Notice.txt in the same folder as the solution.
        """
};

var excludeOption = new Option<string?>("--exclude", "-e")
{
    Description = """
        A regular expression to specify package ids to exclude from output.
        """
};

var recursiveOption = new Option<bool>("--recursive")
{
    Description = """
        A flag to indicate that all dependencies should be scanned recursively.
        """
};

var offlineOption = new Option<bool>("--offline")
{
    Description = """
        A flag to indicate that only the locally cached packages should be scanned (requires a restore beforehand).
        """
};

var verboseOption = new Option<bool>("--verbose")
{
    Description = """
        Make the operation more talkative.
        """
};

// Register options
rootCommand.Options.Add(inputOption);
rootCommand.Options.Add(outputOption);
rootCommand.Options.Add(excludeOption);
rootCommand.Options.Add(recursiveOption);
rootCommand.Options.Add(offlineOption);
rootCommand.Options.Add(verboseOption);


var visualStudioInstance = MSBuildLocator
    .QueryVisualStudioInstances()
    .MaxBy(instance => instance.Version);

if (visualStudioInstance is null)
{
    Output.WriteError("No Visual Studio instance with MSBuild was found.");
    return 1;
}

MSBuildLocator.RegisterInstance(visualStudioInstance);

// .NET SDK は、MSBuild の実行環境と一緒に NuGet.Frameworks.dll を提供します。MSBuildLocator は、そのSDKにあるアセンブリを使用する設計です。
// そのためcsprojでNuGet.FrameworksにExcludeAssets="runtime"を指定し、NuGet.Frameworks.dll が EXE の出力先にコピーされなくしています。

var loadedAssembly = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => a.GetName().Name == "NuGet.Frameworks");
if (loadedAssembly is null)
{
    var nugetFrameworksPath = Path.Combine(visualStudioInstance.MSBuildPath, "NuGet.Frameworks.dll");
    loadedAssembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(nugetFrameworksPath);
#if DEBUG
    Output.WriteLine($"loaded {loadedAssembly.GetName()}");
#endif
}


// Set action
rootCommand.SetAction(async parseResult =>
{
    var input = parseResult.GetValue(inputOption)!;
    var output = parseResult.GetValue(outputOption);
    var exclude = parseResult.GetValue(excludeOption);
    var recursive = parseResult.GetValue(recursiveOption);
    var offline = parseResult.GetValue(offlineOption);
    var verbose = parseResult.GetValue(verboseOption);

    //CUIでは通常、SynchronizationContext が存在しないため、ConfigureAwait(false) を指定しても実質的な違いがないケースがほとんどです。
    return await Run(input, output, exclude, recursive, offline, verbose).ConfigureAwait(false);
});

// Parse and invoke
return await rootCommand.Parse(args).InvokeAsync().ConfigureAwait(false);

static async Task<int> Run(
    FileInfo input,
    string? output,
    string? exclude,
    bool recursive,
    bool offline,
    bool verbose)
{
    try
    {
        using var builder = new Builder(
            input,
            output ?? "Notice.txt",
            exclude,
            recursive,
            offline,
            verbose);

        return await builder.Build().ConfigureAwait(false);
    }
    catch (IOException ex)
    {
        Output.WriteError($"File operation failed: {ex.Message}");
        return 1;
    }
    catch (UnauthorizedAccessException ex)
    {
        Output.WriteError($"Access denied: {ex.Message}");
        return 1;
    }
    catch (InvalidOperationException ex)
    {
        Output.WriteError($"Invalid operation: {ex.Message}");
        return 1;
    }
    catch (ArgumentException ex)
    {
        Output.WriteError($"Invalid argument: {ex.Message}");
        return 1;
    }
#pragma warning disable CA1031
    catch (Exception ex)
    {
        Output.WriteError($"Execution failed: {ex}");
        return 1;
    }
#pragma warning restore CA1031
}
