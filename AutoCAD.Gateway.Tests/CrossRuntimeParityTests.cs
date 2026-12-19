using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using AutoCAD.McpServer.Server;
using AutoCAD.McpServer.Services;
using static AutoCAD.Gateway.Tests.TestAssert;

namespace AutoCAD.Gateway.Tests;

internal static class CrossRuntimeParityTests
{
    private const string PythonExportScript = """
import json
import autocad_mcp.server  # noqa: F401 - ensures all tools are registered in catalog
from autocad_mcp.client import AutoCADGatewayClient
from autocad_mcp.tool_mode import (
    catalog,
    resolve_compound_annotations,
    resolve_tool_annotations,
)

domains = [
    {"key": d.key, "compound_name": d.compound_name}
    for d in catalog.domains()
]

tools = []
for entry in catalog.entries(include_aliases=True):
    schema = entry.tool_meta.parameters
    props = schema.get("properties", {}) if isinstance(schema, dict) else {}
    req_set = set(schema.get("required", [])) if isinstance(schema, dict) else set()
    params = [
        {"name": pname, "required": pname in req_set}
        for pname in props.keys()
    ]
    ann = resolve_tool_annotations(entry.alias_of or entry.name)
    tools.append(
        {
            "name": entry.name,
            "domain": entry.domain,
            "core": bool(entry.core),
            "alias_of": entry.alias_of,
            "parameters": params,
            "annotations": {
                "readOnlyHint": bool(ann.readOnlyHint),
                "destructiveHint": bool(ann.destructiveHint),
                "idempotentHint": bool(ann.idempotentHint),
                "openWorldHint": bool(ann.openWorldHint),
            },
        }
    )

compound_annotations = {}
for d in catalog.domains():
    cann = resolve_compound_annotations(d.key, catalog)
    compound_annotations[d.compound_name] = {
        "readOnlyHint": bool(cann.readOnlyHint),
        "destructiveHint": bool(cann.destructiveHint),
        "idempotentHint": bool(cann.idempotentHint),
        "openWorldHint": bool(cann.openWorldHint),
    }

payload = {
    "domains": domains,
    "tools": tools,
    "compound_annotations": compound_annotations,
    "heavy_endpoints": sorted(AutoCADGatewayClient._HEAVY_ENDPOINTS),
}
print(json.dumps(payload))
""";

    public static async Task RunAllAsync(
        Action<string, Action> run,
        Func<string, Func<Task>, Task> runAsync)
    {
        await runAsync(
            "Cross-runtime parity: Python FastMCP and .NET AutoCADToolCatalog match across all 90 tools, 10 domains, 28 core, 14 aliases, schemas, and annotations",
            TestCrossRuntimeToolParityAsync);
        await runAsync(
            "Route integrity: GatewayToolCatalog, RequestRouter, .NET client, and Python client routes and heavy-endpoint allowlists match exactly",
            TestRouteIntegrityAsync);
    }

    public static string ExportDotNetMetadataJson()
    {
        var catalog = new AutoCADToolCatalog();

        var domains = catalog.Domains
            .Select(d => new
            {
                key = d.Domain,
                compound_name = d.CompoundToolName,
            })
            .ToArray();

        var tools = catalog.AllActions
            .Select(a =>
            {
                ToolAnnotationSpec ann = ToolAnnotationPolicy.ResolveForTool(a.AliasOf ?? a.Name);
                return new
                {
                    name = a.Name,
                    domain = a.Domain,
                    core = a.IsCore,
                    alias_of = a.AliasOf,
                    parameters = a.Parameters.Select(p => new
                    {
                        name = p.CanonicalName,
                        required = p.IsRequired,
                    }).ToArray(),
                    annotations = new
                    {
                        readOnlyHint = ann.ReadOnly,
                        destructiveHint = ann.Destructive,
                        idempotentHint = ann.Idempotent,
                        openWorldHint = ann.OpenWorld,
                    },
                };
            })
            .ToArray();

        var compoundAnnotations = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (ToolDomainDescriptor domain in catalog.Domains)
        {
            ToolAnnotationSpec spec = ToolAnnotationPolicy.ResolveForCompoundDomain(domain.CanonicalActionsByName.Keys);
            compoundAnnotations[domain.CompoundToolName] = new
            {
                readOnlyHint = spec.ReadOnly,
                destructiveHint = spec.Destructive,
                idempotentHint = spec.Idempotent,
                openWorldHint = spec.OpenWorld,
            };
        }

        var gatewayRoutes = GatewayToolCatalog.All
            .Select(t => new { method = t.Method, route = t.Route })
            .ToArray();

        var heavyEndpoints = AutoCADGatewayClient.HeavyEndpoints
            .Select(ep => ep.Trim('/').ToLowerInvariant())
            .OrderBy(ep => ep, StringComparer.Ordinal)
            .ToArray();

        return JsonSerializer.Serialize(new
        {
            domains,
            tools,
            compound_annotations = compoundAnnotations,
            gateway_routes = gatewayRoutes,
            heavy_endpoints = heavyEndpoints,
        });
    }

    private static string ResolveRepoRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "AutoCAD.McpPython")) &&
                Directory.Exists(Path.Combine(current.FullName, "AutoCAD.Gateway.Contracts")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException(
            $"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private static async Task<JsonDocument> ExportPythonMetadataAsync(string repoRoot)
    {
        string pythonProjectDir = Path.Combine(repoRoot, "AutoCAD.McpPython");
        string pythonSrcDir = Path.Combine(pythonProjectDir, "src");

        string venvPython = OperatingSystem.IsWindows()
            ? Path.Combine(pythonProjectDir, ".venv", "Scripts", "python.exe")
            : Path.Combine(pythonProjectDir, ".venv", "bin", "python");

        ProcessStartInfo psi;
        if (File.Exists(venvPython))
        {
            psi = new ProcessStartInfo(venvPython)
            {
                WorkingDirectory = pythonProjectDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(PythonExportScript);
        }
        else
        {
            psi = new ProcessStartInfo("uv")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--directory");
            psi.ArgumentList.Add(pythonProjectDir);
            psi.ArgumentList.Add("--frozen");
            psi.ArgumentList.Add("python");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(PythonExportScript);
        }

        string existingPythonPath = Environment.GetEnvironmentVariable("PYTHONPATH") ?? string.Empty;
        psi.Environment["PYTHONPATH"] = string.IsNullOrEmpty(existingPythonPath)
            ? pythonSrcDir
            : $"{pythonSrcDir}{Path.PathSeparator}{existingPythonPath}";

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start Python metadata export subprocess.");

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync();
        string stdout = await stdoutTask;
        string stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Python metadata export failed (exit {process.ExitCode}): {stderr}");
        }

        return JsonDocument.Parse(stdout);
    }

    private static async Task TestCrossRuntimeToolParityAsync()
    {
        string repoRoot = ResolveRepoRoot();
        using JsonDocument pyDoc = await ExportPythonMetadataAsync(repoRoot);
        using JsonDocument netDoc = JsonDocument.Parse(ExportDotNetMetadataJson());

        var diffs = new List<string>();

        // 1. Domains (10 domains + compound tool names)
        Dictionary<string, string> netDomains = ReadDomains(netDoc.RootElement);
        Dictionary<string, string> pyDomains = ReadDomains(pyDoc.RootElement);
        AssertEqual(10, netDomains.Count, ".NET catalog exposes 10 domains");
        AssertEqual(10, pyDomains.Count, "Python catalog exposes 10 domains");
        CompareDictionaries("domain", netDomains, pyDomains, diffs);

        // 2. Tools (90 total, 28 core, 14 aliases, parameters, required flags, annotations)
        Dictionary<string, ToolSnapshot> netTools = ReadTools(netDoc.RootElement);
        Dictionary<string, ToolSnapshot> pyTools = ReadTools(pyDoc.RootElement);

        AssertEqual(90, netTools.Count, ".NET catalog exposes 90 tools");
        AssertEqual(90, pyTools.Count, "Python catalog exposes 90 tools");
        AssertEqual(28, netTools.Values.Count(t => t.Core), ".NET catalog exposes 28 core tools");
        AssertEqual(28, pyTools.Values.Count(t => t.Core), "Python catalog exposes 28 core tools");
        AssertEqual(14, netTools.Values.Count(t => t.AliasOf is not null), ".NET catalog exposes 14 aliases");
        AssertEqual(14, pyTools.Values.Count(t => t.AliasOf is not null), "Python catalog exposes 14 aliases");

        foreach (string onlyInNet in netTools.Keys.Except(pyTools.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            diffs.Add($"Tool '{onlyInNet}' exists in .NET but is missing in Python.");
        }

        foreach (string onlyInPy in pyTools.Keys.Except(netTools.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            diffs.Add($"Tool '{onlyInPy}' exists in Python but is missing in .NET.");
        }

        foreach (string toolName in netTools.Keys.Intersect(pyTools.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            ToolSnapshot net = netTools[toolName];
            ToolSnapshot py = pyTools[toolName];

            if (!string.Equals(net.Domain, py.Domain, StringComparison.Ordinal))
            {
                diffs.Add($"Tool '{toolName}' domain mismatch: .NET='{net.Domain}', Python='{py.Domain}'.");
            }

            if (net.Core != py.Core)
            {
                diffs.Add($"Tool '{toolName}' core mismatch: .NET={net.Core}, Python={py.Core}.");
            }

            if (!string.Equals(net.AliasOf, py.AliasOf, StringComparison.Ordinal))
            {
                diffs.Add($"Tool '{toolName}' alias_of mismatch: .NET='{net.AliasOf ?? "<none>"}', Python='{py.AliasOf ?? "<none>"}'.");
            }

            if (net.Annotations != py.Annotations)
            {
                diffs.Add($"Tool '{toolName}' annotations mismatch: .NET={net.Annotations}, Python={py.Annotations}.");
            }

            CompareParameters(toolName, net.Parameters, py.Parameters, diffs);
        }

        // 3. Compound domain annotations
        Dictionary<string, AnnotationSnapshot> netCompound = ReadCompoundAnnotations(netDoc.RootElement);
        Dictionary<string, AnnotationSnapshot> pyCompound = ReadCompoundAnnotations(pyDoc.RootElement);
        foreach (string compoundName in netCompound.Keys.Union(pyCompound.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (!netCompound.TryGetValue(compoundName, out AnnotationSnapshot? netAnn))
            {
                diffs.Add($"Compound tool '{compoundName}' missing in .NET.");
            }
            else if (!pyCompound.TryGetValue(compoundName, out AnnotationSnapshot? pyAnn))
            {
                diffs.Add($"Compound tool '{compoundName}' missing in Python.");
            }
            else if (netAnn != pyAnn)
            {
                diffs.Add($"Compound tool '{compoundName}' annotations mismatch: .NET={netAnn}, Python={pyAnn}.");
            }
        }

        if (diffs.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cross-runtime tool parity failed with {diffs.Count} difference(s):\n- {string.Join("\n- ", diffs)}");
        }
    }

    private static async Task TestRouteIntegrityAsync()
    {
        string repoRoot = ResolveRepoRoot();
        using JsonDocument pyDoc = await ExportPythonMetadataAsync(repoRoot);

        // 1. Verify GatewayToolCatalog.All matches RequestRouter.cs registrations and GatewayRoutes constants.
        string routerPath = Path.Combine(repoRoot, "AutoCAD.Gateway", "Server", "RequestRouter.cs");
        AssertTrue(File.Exists(routerPath), $"RequestRouter.cs must exist at '{routerPath}'");
        string routerSource = await File.ReadAllTextAsync(routerPath, Encoding.UTF8);

        Dictionary<string, string> routeConstants = typeof(GatewayRoutes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string) && f.IsLiteral)
            .ToDictionary(
                f => f.Name,
                f => (string)f.GetRawConstantValue()!,
                StringComparer.Ordinal);

        var routerMatches = Regex.Matches(
            routerSource,
            @"\b(?:add|RegisterCivil)\(\s*""(GET|POST)""\s*,\s*GatewayRoutes\.(\w+)");

        var routerRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedConstants = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in routerMatches)
        {
            string method = match.Groups[1].Value;
            string constName = match.Groups[2].Value;
            AssertTrue(
                routeConstants.TryGetValue(constName, out string? routePath),
                $"RequestRouter.cs references unknown GatewayRoutes.{constName}");
            usedConstants.Add(constName);
            AssertTrue(
                routerRoutes.Add($"{method} {routePath}"),
                $"Duplicate route registration in RequestRouter.cs: {method} {routePath}");
        }

        var catalogRoutes = new HashSet<string>(
            GatewayToolCatalog.All.Select(t => $"{t.Method} {t.Route}"),
            StringComparer.OrdinalIgnoreCase);

        var missingInRouter = catalogRoutes.Except(routerRoutes, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var extraInRouter = routerRoutes.Except(catalogRoutes, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.Ordinal).ToList();
        AssertTrue(
            missingInRouter.Count == 0 && extraInRouter.Count == 0,
            $"GatewayToolCatalog vs RequestRouter route mismatch. Missing in router: [{string.Join(", ", missingInRouter)}]; Extra in router: [{string.Join(", ", extraInRouter)}]");

        var unusedConstants = routeConstants.Keys.Except(usedConstants, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        AssertTrue(
            unusedConstants.Count == 0,
            $"Unused GatewayRoutes constants not registered in RequestRouter.cs: [{string.Join(", ", unusedConstants)}]");

        // 2. Verify .NET and Python heavy-endpoint allowlists match exactly and every entry exists in GatewayToolCatalog.All.
        var catalogNormalizedPaths = new HashSet<string>(
            GatewayToolCatalog.All.Select(t => t.Route.Trim('/').ToLowerInvariant()),
            StringComparer.Ordinal);

        var netHeavy = new HashSet<string>(
            AutoCADGatewayClient.HeavyEndpoints.Select(e => e.Trim('/').ToLowerInvariant()),
            StringComparer.Ordinal);
        var pyHeavy = new HashSet<string>(
            pyDoc.RootElement.GetProperty("heavy_endpoints").EnumerateArray()
                .Select(e => (e.GetString() ?? string.Empty).Trim('/').ToLowerInvariant()),
            StringComparer.Ordinal);

        AssertTrue(!netHeavy.Contains("documents/purge-audit"), ".NET HeavyEndpoints must not contain dead route documents/purge-audit");
        AssertTrue(!pyHeavy.Contains("documents/purge-audit"), "Python _HEAVY_ENDPOINTS must not contain dead route documents/purge-audit");

        var unknownNetHeavy = netHeavy.Except(catalogNormalizedPaths, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        AssertTrue(
            unknownNetHeavy.Count == 0,
            $".NET HeavyEndpoints contains routes absent from GatewayToolCatalog.All: [{string.Join(", ", unknownNetHeavy)}]");

        var unknownPyHeavy = pyHeavy.Except(catalogNormalizedPaths, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        AssertTrue(
            unknownPyHeavy.Count == 0,
            $"Python _HEAVY_ENDPOINTS contains routes absent from GatewayToolCatalog.All: [{string.Join(", ", unknownPyHeavy)}]");

        var onlyInNetHeavy = netHeavy.Except(pyHeavy, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var onlyInPyHeavy = pyHeavy.Except(netHeavy, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        AssertTrue(
            onlyInNetHeavy.Count == 0 && onlyInPyHeavy.Count == 0,
            $"Heavy-endpoint allowlist drift between .NET and Python. Only in .NET: [{string.Join(", ", onlyInNetHeavy)}]; Only in Python: [{string.Join(", ", onlyInPyHeavy)}]");
    }

    private static Dictionary<string, string> ReadDomains(JsonElement root)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonElement item in root.GetProperty("domains").EnumerateArray())
        {
            map[item.GetProperty("key").GetString()!] = item.GetProperty("compound_name").GetString()!;
        }

        return map;
    }

    private static Dictionary<string, ToolSnapshot> ReadTools(JsonElement root)
    {
        var map = new Dictionary<string, ToolSnapshot>(StringComparer.Ordinal);
        foreach (JsonElement item in root.GetProperty("tools").EnumerateArray())
        {
            string name = item.GetProperty("name").GetString()!;
            string domain = item.GetProperty("domain").GetString()!;
            bool core = item.GetProperty("core").GetBoolean();
            JsonElement aliasEl = item.GetProperty("alias_of");
            string? aliasOf = aliasEl.ValueKind == JsonValueKind.Null ? null : aliasEl.GetString();

            var parameters = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (JsonElement paramEl in item.GetProperty("parameters").EnumerateArray())
            {
                parameters[paramEl.GetProperty("name").GetString()!] = paramEl.GetProperty("required").GetBoolean();
            }

            AnnotationSnapshot ann = ReadAnnotation(item.GetProperty("annotations"));
            map[name] = new ToolSnapshot(name, domain, core, aliasOf, parameters, ann);
        }

        return map;
    }

    private static Dictionary<string, AnnotationSnapshot> ReadCompoundAnnotations(JsonElement root)
    {
        var map = new Dictionary<string, AnnotationSnapshot>(StringComparer.Ordinal);
        foreach (JsonProperty prop in root.GetProperty("compound_annotations").EnumerateObject())
        {
            map[prop.Name] = ReadAnnotation(prop.Value);
        }

        return map;
    }

    private static AnnotationSnapshot ReadAnnotation(JsonElement el) => new(
        el.GetProperty("readOnlyHint").GetBoolean(),
        el.GetProperty("destructiveHint").GetBoolean(),
        el.GetProperty("idempotentHint").GetBoolean(),
        el.GetProperty("openWorldHint").GetBoolean());

    private static void CompareDictionaries(
        string label,
        Dictionary<string, string> net,
        Dictionary<string, string> py,
        List<string> diffs)
    {
        foreach (string key in net.Keys.Union(py.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (!net.TryGetValue(key, out string? netVal))
            {
                diffs.Add($"Missing {label} '{key}' in .NET (Python='{py[key]}').");
            }
            else if (!py.TryGetValue(key, out string? pyVal))
            {
                diffs.Add($"Missing {label} '{key}' in Python (.NET='{netVal}').");
            }
            else if (!string.Equals(netVal, pyVal, StringComparison.Ordinal))
            {
                diffs.Add($"{label} '{key}' mismatch: .NET='{netVal}', Python='{pyVal}'.");
            }
        }
    }

    private static void CompareParameters(
        string toolName,
        Dictionary<string, bool> netParams,
        Dictionary<string, bool> pyParams,
        List<string> diffs)
    {
        foreach (string p in netParams.Keys.Except(pyParams.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            diffs.Add($"Tool '{toolName}' parameter '{p}' exists in .NET but is missing in Python.");
        }

        foreach (string p in pyParams.Keys.Except(netParams.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            diffs.Add($"Tool '{toolName}' parameter '{p}' exists in Python but is missing in .NET.");
        }

        foreach (string p in netParams.Keys.Intersect(pyParams.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            if (netParams[p] != pyParams[p])
            {
                diffs.Add($"Tool '{toolName}' parameter '{p}' required mismatch: .NET={netParams[p]}, Python={pyParams[p]}.");
            }
        }
    }

    private sealed record AnnotationSnapshot(
        bool ReadOnlyHint,
        bool DestructiveHint,
        bool IdempotentHint,
        bool OpenWorldHint);

    private sealed record ToolSnapshot(
        string Name,
        string Domain,
        bool Core,
        string? AliasOf,
        Dictionary<string, bool> Parameters,
        AnnotationSnapshot Annotations);
}
