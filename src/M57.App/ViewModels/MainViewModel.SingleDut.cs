using M57.App.Localization;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.App.ViewModels;

public partial class MainViewModel
{
    public bool SingleDutEcuConnected => Hub.EcuConnected;
    public bool SingleDutAgentConnected => Hub.AgentConnected;

    public string SingleDutEcuStatusDetail => SingleDutEcuConnected ? Loc.F("Conn.EcuConnectedEndpoint", Hub.EcuEndpoint) : Loc.T("Conn.EcuDisconnected");
    public string SingleDutAgentStatusText => SingleDutAgentConnected && Hub.Agent.Version.Length > 0 ? $"Agent {Hub.Agent.Version}" : "Agent";
    public bool SingleDutAgentVersionMismatch => SingleDutAgentConnected && Hub.Agent.Version.Length > 0 &&
        SelectedProfile?.Agent.ExpectedVersion is { Length: > 0 } expected &&
        !string.Equals(expected, Hub.Agent.Version, StringComparison.Ordinal);

    public string SingleDutAgentStatusDetail
    {
        get
        {
            if (!SingleDutAgentConnected) return Loc.T("Conn.AgentDisconnected");
            var version = Hub.Agent.Version.Length == 0 ? Loc.T("Common.Unknown") : Hub.Agent.Version;
            var detail = Loc.F("Conn.AgentConnectedDetail", Hub.Agent.Host, Hub.Agent.Port, version);
            return SingleDutAgentVersionMismatch ? Loc.F("Conn.AgentExpectedVersion", detail, SelectedProfile!.Agent.ExpectedVersion!) : detail;
        }
    }

    private void RefreshSingleDutConnectionStatus()
    {
        OnPropertyChanged(nameof(SingleDutEcuConnected));
        OnPropertyChanged(nameof(SingleDutAgentConnected));
        OnPropertyChanged(nameof(SingleDutEcuStatusDetail));
        OnPropertyChanged(nameof(SingleDutAgentStatusText));
        OnPropertyChanged(nameof(SingleDutAgentVersionMismatch));
        OnPropertyChanged(nameof(SingleDutAgentStatusDetail));
    }

    private List<TestItemDefinition> AddSingleDutSelectionConnections(ProductProfile profile, List<TestItemDefinition> items)
    {
        // Keep explicit connection steps in the order chosen by the script.
        var agentPlanned = items.Any(item => item.Executor == SequenceConnection.Executor && item.Command == "Agent");
        var ecuPlanned = items.Any(item => item.Executor == SequenceConnection.Executor && item.Command == "ECU");
        var sequence = new List<TestItemDefinition>(items.Count + 2);
        foreach (var item in items)
        {
            if (!agentPlanned && _debugRegistry.Find(item.Executor)?.RequiresAgent(item) == true)
            {
                var (host, port) = Hub.ResolveAgentEndpoint(profile, Project);
                if (!Hub.AgentConnected || !string.Equals(Hub.Agent.Host, host, StringComparison.OrdinalIgnoreCase) || Hub.Agent.Port != port)
                    sequence.Add(SingleDutConnectionStep(SequenceConnection.Agent));
                agentPlanned = true;
            }
            if (!ecuPlanned && ScriptDebugRunner.RequiresEcuConnection(item))
            {
                if (!Hub.IsConnectedTo(profile, Project))
                    sequence.Add(SingleDutConnectionStep(SequenceConnection.Ecu));
                ecuPlanned = true;
            }
            sequence.Add(item);
        }
        return sequence;
    }

    private TestItemDefinition SingleDutConnectionStep(string id)
    {
        var step = _nodeById.TryGetValue(id, out var node) && node.Definition is { Executor: SequenceConnection.Executor } definition
            ? definition.Clone()
            : SequenceConnection.Create(id)!;
        step.AbortOnFail = true;
        return step;
    }
}
