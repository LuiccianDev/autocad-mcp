using System;
using System.Security.Cryptography;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AutoCAD.Gateway.Contracts;
using AutoCAD.Gateway.Core;
using AutoCAD.Gateway.Server;

namespace AutoCAD.Gateway.Commands;

/// <summary>
/// Registers and manages AutoCAD console commands controlling the lifecycle of AutoCAD AI Gateway.
/// </summary>
public sealed class GatewayCommands
{
    /// <summary>
    /// AutoCAD console command 'AI_START_SERVER' starts the loopback Gateway server.
    /// </summary>
    [CommandMethod("AI_START_SERVER")]
    public void StartServerCommand()
    {
        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        DocumentSessionManager.ObserveActiveDocument(doc.Name);

        try
        {
            int requestedPort = GatewayProtocol.ResolveConfiguredPort();
            if (HttpGatewayServer.Instance.IsRunning)
            {
                ed.WriteMessage($"\n>>> [NOTICE] AI Gateway Server is already running on 127.0.0.1:{HttpGatewayServer.Instance.BoundPort}\n");
                return;
            }

            HttpGatewayServer.Instance.Start(requestedPort);
            ed.WriteMessage($"\n>>> [ON] AI Gateway Server listening on http://127.0.0.1:{HttpGatewayServer.Instance.BoundPort}/\n");
            if (!string.IsNullOrEmpty(HttpGatewayServer.Instance.InstanceFilePath))
            {
                ed.WriteMessage($">>> Instance descriptor: {HttpGatewayServer.Instance.InstanceFilePath}\n");
            }
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage($"\n>>> [ERROR] Could not start Gateway server: {ex.Message}\n");
        }
    }

    /// <summary>
    /// AutoCAD console command 'AI_STOP_SERVER' shuts down the loopback Gateway server.
    /// </summary>
    [CommandMethod("AI_STOP_SERVER")]
    public void StopServerCommand()
    {
        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        if (!EnsureInteractiveConsoleInvocation(ed, "AI_STOP_SERVER")) return;

        try
        {
            HttpGatewayServer.Instance.Stop();
            ed.WriteMessage("\n>>> [OFF] AI Gateway Server stopped successfully.\n");
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage($"\n>>> [ERROR] Error stopping Gateway server: {ex.Message}\n");
        }
    }

    /// <summary>
    /// AutoCAD console command 'AI_SHOW_CONFIG' displays server network status and masked token.
    /// </summary>
    [CommandMethod("AI_SHOW_CONFIG")]
    public void ShowConfigCommand()
    {
        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;

        string token = HttpGatewayServer.ActiveToken;
        string maskedToken = MaskToken(token);

        int port = HttpGatewayServer.Instance.IsRunning
            ? HttpGatewayServer.Instance.BoundPort
            : GatewayProtocol.ResolveConfiguredPort();
        string status = HttpGatewayServer.Instance.IsRunning
            ? $"[ACTIVE on 127.0.0.1:{port}]"
            : $"[STOPPED (configured port {port})]";

        ed.WriteMessage("\n=======================================================");
        ed.WriteMessage("\n>>> [AUTOCAD AI GATEWAY CONFIGURATION]");
        ed.WriteMessage($"\n>>> Server Status:   {status}");
        ed.WriteMessage($"\n>>> Listening URL:   http://127.0.0.1:{port}/");
        ed.WriteMessage($"\n>>> Active Token (X-Gateway-Token): {maskedToken}");
        ed.WriteMessage($"\n>>> Edit Guard:      {(DocumentSessionManager.EditGuardEnabled ? "ENABLED (requires new_drawing or AI_ALLOW_EDIT)" : "DISABLED")}");
        ed.WriteMessage($"\n>>> Restricted Mode: {(DocumentSessionManager.RestrictedExecutionEnabled ? "ENABLED (/execute and /lisp/* blocked)" : "DISABLED")}");
        if (!string.IsNullOrEmpty(HttpGatewayServer.Instance.InstanceFilePath))
        {
            ed.WriteMessage($"\n>>> Instance File:   {HttpGatewayServer.Instance.InstanceFilePath}");
        }
        ed.WriteMessage("\n>>> Useful commands: AI_START_SERVER, AI_STOP_SERVER, AI_SHOW_CONFIG, AI_SET_TOKEN, AI_GENERATE_TOKEN, AI_ALLOW_EDIT, AI_EDIT_GUARD, AI_RESTRICTED_MODE");
        ed.WriteMessage("\n=======================================================\n");
    }

    /// <summary>
    /// AutoCAD console command 'AI_ALLOW_EDIT' marks the active drawing as Gateway-managed
    /// so mutating MCP requests are permitted while Edit Guard is enabled.
    /// </summary>
    [CommandMethod("AI_ALLOW_EDIT")]
    public void AllowEditCommand()
    {
        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        if (!EnsureInteractiveConsoleInvocation(ed, "AI_ALLOW_EDIT")) return;

        DocumentSession session = DocumentSessionManager.GetOrCreate(doc, markManaged: true);
        ed.WriteMessage($"\n>>> [EDIT GUARD] Drawing '{doc.Name}' is now UNLOCKED for Gateway edits (session {session.Id}).\n");
    }

    /// <summary>
    /// AutoCAD console command 'AI_EDIT_GUARD' toggles Edit Guard protection on pre-existing drawings.
    /// </summary>
    [CommandMethod("AI_EDIT_GUARD")]
    public void ToggleEditGuardCommand()
    {
        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        if (!EnsureInteractiveConsoleInvocation(ed, "AI_EDIT_GUARD")) return;

        bool next = !DocumentSessionManager.EditGuardEnabled;
        DocumentSessionManager.EditGuardEnabled = next;
        ed.WriteMessage($"\n>>> [EDIT GUARD] Protection is now {(next ? "ENABLED" : "DISABLED")}.\n");
    }

    /// <summary>
    /// AutoCAD console command 'AI_RESTRICTED_MODE' toggles restricted execution mode blocking
    /// /execute, /lisp/eval, and /lisp/load without editing system environment variables.
    /// </summary>
    [CommandMethod("AI_RESTRICTED_MODE")]
    public void ToggleRestrictedModeCommand()
    {
        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        if (!EnsureInteractiveConsoleInvocation(ed, "AI_RESTRICTED_MODE")) return;

        bool next = !DocumentSessionManager.RestrictedExecutionEnabled;
        DocumentSessionManager.RestrictedExecutionEnabled = next;
        ed.WriteMessage($"\n>>> [RESTRICTED MODE] Raw CLI and AutoLISP execution is now {(next ? "BLOCKED (ENABLED)" : "ALLOWED (DISABLED)")}.\n");
    }

    /// <summary>
    /// AutoCAD console command 'AI_SET_TOKEN' sets the session token in memory and updates the instance file.
    /// </summary>
    [CommandMethod("AI_SET_TOKEN")]
    public void SetTokenCommand()
    {
        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        if (!EnsureInteractiveConsoleInvocation(ed, "AI_SET_TOKEN")) return;

        ed.WriteMessage("\n>>> [WARNING] Input is echoed in plaintext to the AutoCAD command history and log file. Prefer AI_GENERATE_TOKEN to mint a 256-bit token without echoing it.\n");

        PromptStringOptions options = new("\n>>> Enter new security token for AI Gateway: ")
        {
            AllowSpaces = false
        };

        PromptResult result = ed.GetString(options);
        if (result.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(result.StringResult))
        {
            ed.WriteMessage("\n>>> [NOTICE] Operation cancelled or empty token.\n");
            return;
        }

        string candidate = result.StringResult.Trim();
        if (candidate.Length < 16)
        {
            ed.WriteMessage("\n>>> [ERROR] Token must be at least 16 characters long. Use AI_GENERATE_TOKEN for a 256-bit token.\n");
            return;
        }

        foreach (char c in candidate)
        {
            if (char.IsControl(c))
            {
                ed.WriteMessage("\n>>> [ERROR] Token must not contain control characters.\n");
                return;
            }
        }

        ApplySessionToken(ed, candidate, "SECURITY TOKEN UPDATED IN MEMORY");
    }

    /// <summary>
    /// AutoCAD console command 'AI_GENERATE_TOKEN' generates a new cryptographic session token.
    /// </summary>
    [CommandMethod("AI_GENERATE_TOKEN")]
    public void GenerateTokenCommand()
    {
        Document? doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Editor ed = doc.Editor;
        if (!EnsureInteractiveConsoleInvocation(ed, "AI_GENERATE_TOKEN")) return;

        string newToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        ApplySessionToken(ed, newToken, "NEW SESSION TOKEN GENERATED AND APPLIED");
    }

    private static bool EnsureInteractiveConsoleInvocation(Editor ed, string commandName)
    {
        int cmdActive = 0;
        try
        {
            object? raw = Autodesk.AutoCAD.ApplicationServices.Application.GetSystemVariable("CMDACTIVE");
            cmdActive = Convert.ToInt32(raw, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            // If CMDACTIVE cannot be read, fall back to Gateway in-flight flags.
        }

        if (!SecurityPolicy.IsInteractiveConsoleCommandAllowed(
            cmdActive,
            AutoCAD.Gateway.Services.LispBridge.IsEvaluating,
            AutoCADCommandDispatcher.IsExecuteInFlight))
        {
            ed.WriteMessage(
                $"\n>>> [SECURITY] '{commandName}' can only be run interactively from the AutoCAD command line (blocked during scripts, AutoLISP, or Gateway /execute).\n");
            return false;
        }

        return true;
    }

    private static void ApplySessionToken(Editor ed, string newToken, string heading)
    {
        HttpGatewayServer.ActiveToken = newToken;
        HttpGatewayServer.Instance.RefreshInstanceDescriptor();

        ed.WriteMessage("\n=======================================================");
        ed.WriteMessage($"\n>>> [{heading}]");
        ed.WriteMessage($"\n>>> Masked Token: {MaskToken(newToken)}");
        if (!string.IsNullOrEmpty(HttpGatewayServer.Instance.InstanceFilePath))
        {
            ed.WriteMessage($"\n>>> Instance file refreshed: {HttpGatewayServer.Instance.InstanceFilePath}");
        }
        else
        {
            ed.WriteMessage("\n>>> Token active in memory for next AI_START_SERVER.");
        }
        ed.WriteMessage("\n=======================================================\n");
    }

    private static string MaskToken(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return "(minted on AI_START_SERVER)";
        }

        return token.Length > 8 ? $"{token[..4]}****{token[^4..]}" : "****";
    }
}
