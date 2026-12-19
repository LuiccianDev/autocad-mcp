using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using AutoCAD.McpServer.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutoCAD.McpServer.Server;

/// <summary>
/// Exposes a catalog-described tool directly on <c>tools/list</c> and <c>tools/call</c>
/// using canonical <c>snake_case</c> and <c>anyOf</c> schemas while accepting legacy parameter aliases.
/// </summary>
internal sealed class CatalogDirectMcpServerTool : McpServerTool
{
    private readonly ToolActionDescriptor _action;

    public CatalogDirectMcpServerTool(ToolActionDescriptor action, ToolAnnotationSpec hints)
    {
        _action = action ?? throw new ArgumentNullException(nameof(action));
        ArgumentNullException.ThrowIfNull(hints);

        ProtocolTool = new Tool
        {
            Name = action.Name,
            Description = action.Description,
            InputSchema = action.CompoundInputSchema,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = hints.ReadOnly,
                DestructiveHint = hints.Destructive,
                IdempotentHint = hints.Idempotent,
                OpenWorldHint = hints.OpenWorld,
            },
        };
    }

    public override Tool ProtocolTool { get; }

    public override IReadOnlyList<object> Metadata { get; } = [];

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        IServiceProvider? services = request.Services;
        if (services is null)
        {
            return new CallToolResult
            {
                Content =
                [
                    new TextContentBlock
                    {
                        Text = CadFormat.Error($"Tool '{_action.Name}' could not resolve service '{_action.DeclaringType.Name}'."),
                    },
                ],
            };
        }

        string rawJson = await CompoundDispatcher.InvokeActionAsync(
            _action,
            request.Params?.Arguments,
            type => services.GetRequiredService(type),
            cancellationToken,
            includeCompoundHelpHint: false).ConfigureAwait(false);

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = rawJson }],
        };
    }
}
