using System.Text.Json;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Core.Models;
using PersonalPcAgent.Core.Tools;

namespace PersonalPcAgent.Security;

/// <summary>
/// Fail-closed policy engine enforcing permission classes, workspace root boundaries,
/// read-only root restrictions, and blocked shell/elevation commands (docs/06).
/// </summary>
public sealed class DefaultPolicyEngine : IPolicyEngine
{
    private readonly Func<ExecutionPermissionMode> _modeAccessor;

    public DefaultPolicyEngine() : this(() => ExecutionPermissionMode.AutoReadAskWrite)
    {
    }

    public DefaultPolicyEngine(Func<ExecutionPermissionMode> modeAccessor)
    {
        _modeAccessor = modeAccessor ?? (() => ExecutionPermissionMode.AutoReadAskWrite);
    }

    private static readonly string[] PathArgumentKeys =
    [
        "path", "directory", "workingDirectory", "rootPath", "sourcePath", "destinationPath", "targetPath"
    ];

    private static readonly HashSet<string> BlockedExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "cmd.exe",
        "powershell", "powershell.exe",
        "pwsh", "pwsh.exe",
        "wscript", "wscript.exe",
        "cscript", "cscript.exe",
        "mshta", "mshta.exe",
        "regedit", "regedit.exe",
        "reg", "reg.exe",
        "runas", "runas.exe",
        "schtasks", "schtasks.exe",
        "net", "net.exe",
        "sc", "sc.exe",
        "bash", "bash.exe",
        "wsl", "wsl.exe"
    };

    public PolicyDecision Evaluate(
        ToolDefinition definition,
        ToolInvocationRequest request,
        IReadOnlyList<WorkspaceRoot> approvedRoots)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(approvedRoots);

        if (definition.Maturity == ToolMaturity.Unavailable)
        {
            return new PolicyDecision(false, false, $"Tool '{definition.Name}' is marked unavailable.", "TOOL_UNAVAILABLE");
        }

        if (definition.PermissionClass == ToolPermissionClass.PrivilegedSystemChanging)
        {
            return new PolicyDecision(
                false,
                false,
                "Privileged or system-changing actions are disabled by default and never self-escalate.",
                "PRIVILEGED_ACTION_DISABLED");
        }

        // Block unrestricted shells / system binaries for app.launch and process.run
        if (definition.Name.Equals("app.launch", StringComparison.OrdinalIgnoreCase) &&
            request.Arguments.TryGetValue("app", out var appEl) &&
            appEl.ValueKind == JsonValueKind.String)
        {
            var appVal = Path.GetFileName((appEl.GetString() ?? string.Empty).Trim());
            if (BlockedExecutableNames.Contains(appVal))
            {
                return new PolicyDecision(
                    false,
                    false,
                    $"Launching shell or privileged binary '{appVal}' is blocked by policy.",
                    "POLICY_DENIED");
            }
        }

        if (definition.Name.Equals("process.run", StringComparison.OrdinalIgnoreCase))
        {
            if (approvedRoots.Count == 0)
            {
                return new PolicyDecision(false, false, "No approved workspace roots are registered.", "PATH_DENIED");
            }

            if (!request.Arguments.TryGetValue("workingDirectory", out var wdEl) || wdEl.ValueKind != JsonValueKind.String)
            {
                return new PolicyDecision(false, false, "process.run requires an explicit workingDirectory inside an approved workspace root.", "PATH_DENIED");
            }

            if (request.Arguments.TryGetValue("command", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String)
            {
                var cmdVal = Path.GetFileName((cmdEl.GetString() ?? string.Empty).Trim());
                if (BlockedExecutableNames.Contains(cmdVal))
                {
                    return new PolicyDecision(
                        false,
                        false,
                        $"Command '{cmdVal}' is blocked by policy.",
                        "POLICY_DENIED");
                }
            }
        }

        var checkedAnyPath = false;
        WorkspaceRoot? lastMatchedRoot = null;
        foreach (var key in PathArgumentKeys)
        {
            if (request.Arguments.TryGetValue(key, out var pathArg) && pathArg.ValueKind == JsonValueKind.String)
            {
                checkedAnyPath = true;
                var candidatePath = pathArg.GetString() ?? string.Empty;
                if (!PathSafetyGuard.TryResolveApprovedPath(candidatePath, approvedRoots, out _, out var matchedRoot, out var denialReason))
                {
                    return new PolicyDecision(false, false, denialReason, "PATH_DENIED");
                }

                if (matchedRoot is not null)
                {
                    lastMatchedRoot = matchedRoot;
                    if (definition.SideEffectClass is ToolSideEffectClass.LocalMutation or ToolSideEffectClass.ExternalOrDestructive &&
                        matchedRoot.PermissionProfile.Equals("ReadOnly", StringComparison.OrdinalIgnoreCase))
                    {
                        return new PolicyDecision(
                            false,
                            false,
                            $"Workspace root '{matchedRoot.CanonicalPath}' is ReadOnly; mutations are denied.",
                            "READ_ONLY_ROOT");
                    }
                }
            }
        }

        if (!checkedAnyPath && definition.Name is "fs.list_directory" or "fs.search")
        {
            if (approvedRoots.Count == 0)
            {
                return new PolicyDecision(false, false, "No approved workspace roots are registered.", "PATH_DENIED");
            }
        }

        var mode = _modeAccessor();
        if (mode == ExecutionPermissionMode.AskEverything &&
            (definition.Name.StartsWith("fs.", StringComparison.OrdinalIgnoreCase) ||
             definition.Name is "process.run" or "app.launch" or "browser.navigate" or "browser.click" or "browser.fill"))
        {
            if (request.ExplicitUserApprovalGranted)
            {
                return new PolicyDecision(true, false, "Explicit user confirmation verified.");
            }

            return new PolicyDecision(
                false,
                true,
                $"Ask Everything mode requires explicit confirmation for '{definition.Name}'.",
                "APPROVAL_REQUIRED");
        }

        switch (definition.PermissionClass)
        {
            case ToolPermissionClass.ReadOnlyApprovedScope:
            case ToolPermissionClass.LowRiskLocalAction:
                return new PolicyDecision(true, false, "Permitted within policy bounds.");

            case ToolPermissionClass.ReversibleLocalMutation:
                if (mode == ExecutionPermissionMode.AutonomousApproved &&
                    lastMatchedRoot is not null &&
                    lastMatchedRoot.PermissionProfile.Equals("ReadWrite", StringComparison.OrdinalIgnoreCase))
                {
                    return new PolicyDecision(true, false, "Permitted automatically in Autonomous mode inside ReadWrite approved root.");
                }

                if (request.ExplicitUserApprovalGranted)
                {
                    return new PolicyDecision(true, false, "Explicit user confirmation verified.");
                }

                return new PolicyDecision(
                    false,
                    true,
                    $"Action '{definition.Name}' ({definition.PermissionClass}) requires explicit user confirmation.",
                    "APPROVAL_REQUIRED");

            case ToolPermissionClass.DestructiveOrHardToReverse:
            case ToolPermissionClass.ExternallyVisibleOrSensitive:
                if (request.ExplicitUserApprovalGranted)
                {
                    return new PolicyDecision(true, false, "Explicit user confirmation verified.");
                }

                return new PolicyDecision(
                    false,
                    true,
                    $"Action '{definition.Name}' ({definition.PermissionClass}) requires explicit user confirmation.",
                    "APPROVAL_REQUIRED");

            default:
                return new PolicyDecision(false, false, "Unknown permission class; failing closed.", "POLICY_DENIED");
        }
    }
}
