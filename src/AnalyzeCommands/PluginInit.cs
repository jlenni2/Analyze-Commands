using System.Reflection;
using Autodesk.AutoCAD.Runtime;

// EDU: AutoCAD calls Initialize() once, right after NETLOAD (or autoload) loads this DLL,
// and Terminate() when AutoCAD closes. Only one class per DLL can be the ExtensionApplication.
[assembly: ExtensionApplication(typeof(AnalyzeCommands.PluginInit))]

namespace AnalyzeCommands;

/// <summary>
/// Helps .NET find the DLLs that ship next to AnalyzeCommands.dll (ClosedXML and its
/// own dependencies, such as ExcelNumberFormat and DocumentFormat.OpenXml).
/// </summary>
public class PluginInit : IExtensionApplication
{
    // EDU: The folder this DLL was loaded from. Assembly.Location is the full path of the
    // .dll file on disk; GetDirectoryName trims it to the folder.
    private static readonly string PluginFolder =
        Path.GetDirectoryName(typeof(PluginInit).Assembly.Location) ?? "";

    public void Initialize()
    {
        // EDU: When .NET needs an assembly it can't find in its normal locations (the .NET
        // install and AutoCAD's own folder), it raises AssemblyResolve as a last chance.
        // AutoCAD's folder is not our plugin folder, so a dependency of a dependency
        // (ClosedXML -> ExcelNumberFormat) can be missed without this handler.
        AppDomain.CurrentDomain.AssemblyResolve += ResolveFromPluginFolder;
    }

    public void Terminate()
    {
        AppDomain.CurrentDomain.AssemblyResolve -= ResolveFromPluginFolder;
    }

    private static Assembly? ResolveFromPluginFolder(object? sender, ResolveEventArgs args)
    {
        // args.Name is the full name, e.g. "ExcelNumberFormat, Version=1.1.0.0, Culture=neutral, ...".
        // AssemblyName pulls out just "ExcelNumberFormat".
        string? simpleName = new AssemblyName(args.Name).Name;
        if (string.IsNullOrEmpty(simpleName)) return null;

        string candidate = Path.Combine(PluginFolder, simpleName + ".dll");
        // Returning null tells .NET "not mine"; it then reports the usual load error.
        return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
    }
}
