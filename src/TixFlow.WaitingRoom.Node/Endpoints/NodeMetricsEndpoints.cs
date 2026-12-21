using System.Globalization;
using System.Text;
using TixFlow.WaitingRoom.Node.Cluster;

namespace TixFlow.WaitingRoom.Node.Endpoints;

/// <summary>
/// Exposes a Prometheus text-format scrape endpoint (<c>GET /internal/metrics</c>) on each
/// <c>TixFlow.WaitingRoom.Node</c> instance for QPID, SWIM, TAG, and AI traffic-regime observability.
/// </summary>
public static class NodeMetricsEndpoints
{
    private const string PrometheusContentType = "text/plain; version=0.0.4; charset=utf-8";

    public static IEndpointRouteBuilder MapNodeMetricsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/internal/metrics", (ClusterSessionManager sessions) =>
        {
            var payload = FormatPrometheusMetrics(sessions);
            return Results.Text(payload, PrometheusContentType, Encoding.UTF8);
        });

        return endpoints;
    }

    public static string FormatPrometheusMetrics(ClusterSessionManager sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);

        var status = sessions.GetNodeStatus();
        var nodeLabel = status.NodeId.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder(2048);

        AppendMetricHeader(sb, "tixflow_dvwr_node_known_peers", "Number of known DVWR peers in the local peer directory.", "gauge");
        AppendSample(sb, "tixflow_dvwr_node_known_peers", $"node_id=\"{nodeLabel}\"", status.KnownPeers.Count);

        AppendMetricHeader(sb, "tixflow_dvwr_node_active_sessions", "Number of initialized event sessions on this DVWR node.", "gauge");
        AppendSample(sb, "tixflow_dvwr_node_active_sessions", $"node_id=\"{nodeLabel}\"", status.Sessions.Length);

        if (status.Sessions.Length == 0)
        {
            return sb.ToString();
        }

        AppendSessionMetric(sb, "tixflow_dvwr_node_is_root", "1 when this node is currently the QPID root for the session, otherwise 0.", "gauge",
            nodeLabel, status.Sessions, s => s.IsRoot ? 1 : 0);

        AppendSessionMetric(sb, "tixflow_dvwr_node_waiting_for_parent", "1 while this node is converging on a new QPID parent after a spanning tree change.", "gauge",
            nodeLabel, status.Sessions, s => s.IsWaitingForParentElection ? 1 : 0);

        AppendSessionMetric(sb, "tixflow_dvwr_node_tree_iteration", "Current Dynamic Spanning Tree membership iteration number.", "gauge",
            nodeLabel, status.Sessions, s => s.TreeIteration);

        AppendSessionMetric(sb, "tixflow_dvwr_node_tree_members", "Number of live members in the session spanning tree.", "gauge",
            nodeLabel, status.Sessions, s => s.Members.Length);

        AppendSessionMetric(sb, "tixflow_dvwr_node_tree_neighbors", "Spanning tree degree (direct neighbor count) of this node.", "gauge",
            nodeLabel, status.Sessions, s => s.Neighbors.Length);

        AppendSessionMetric(sb, "tixflow_dvwr_node_conflict_rebuilds_total", "Total deterministic spanning tree rebuilds triggered by concurrent membership conflicts.", "counter",
            nodeLabel, status.Sessions, s => s.ConflictRebuildCount);

        AppendSessionMetric(sb, "tixflow_dvwr_node_local_waiting_tickets", "Waiting tickets held in this node's local QPID priority queue.", "gauge",
            nodeLabel, status.Sessions, s => s.LocalQueueCount);

        AppendSessionMetric(sb, "tixflow_dvwr_node_local_evicted_tickets", "Evicted tickets awaiting Leave claim on this node.", "gauge",
            nodeLabel, status.Sessions, s => s.EvictedCount);

        AppendSessionMetric(sb, "tixflow_dvwr_node_active_passes", "Active issued passes tracked by this node.", "gauge",
            nodeLabel, status.Sessions, s => s.ActivePassCount);

        AppendSessionMetric(sb, "tixflow_dvwr_node_desired_user_count", "Effective TAG desired active user count configured on this node.", "gauge",
            nodeLabel, status.Sessions, s => s.DesiredUserCount);

        AppendSessionMetric(sb, "tixflow_dvwr_node_fast_path_slots_available", "Remaining fast-path direct-pass slots currently held by this node.", "gauge",
            nodeLabel, status.Sessions, s => s.AvailableFastPathSlots);

        AppendSessionMetric(sb, "tixflow_dvwr_node_fast_path_slot_budget", "Cluster fast-path slot budget configured for low-traffic bypass.", "gauge",
            nodeLabel, status.Sessions, s => s.FastPathSlotBudget);

        AppendSessionMetric(sb, "tixflow_dvwr_node_refresh_interval_ms", "Effective client CheckIn refresh interval in milliseconds.", "gauge",
            nodeLabel, status.Sessions, s => s.EffectiveRefreshIntervalMs);

        AppendSessionMetric(sb, "tixflow_dvwr_node_traffic_regime", "Active AI traffic regime (0=Low, 1=Normal, 2=HighSurge).", "gauge",
            nodeLabel, status.Sessions, s => (int)s.TrafficRegime);

        AppendSessionMetric(sb, "tixflow_dvwr_node_eviction_rate_per_second", "Observed EMA TAG eviction rate in users per second.", "gauge",
            nodeLabel, status.Sessions, s => s.ObservedEvictionRatePerSecond);

        AppendSessionMetric(sb, "tixflow_dvwr_node_global_waiting_estimate", "Latest TAG-disseminated cluster-wide waiting ticket count.", "gauge",
            nodeLabel, status.Sessions, s => s.GlobalWaitingEstimate ?? 0);

        AppendSessionMetric(sb, "tixflow_dvwr_node_global_active_estimate", "Latest TAG-disseminated cluster-wide active pass count.", "gauge",
            nodeLabel, status.Sessions, s => s.GlobalActiveEstimate ?? 0);

        return sb.ToString();
    }

    private static void AppendSessionMetric(
        StringBuilder sb,
        string name,
        string help,
        string type,
        string nodeLabel,
        IReadOnlyList<Contracts.SessionStatusDto> sessions,
        Func<Contracts.SessionStatusDto, double> selector)
    {
        AppendMetricHeader(sb, name, help, type);
        foreach (var session in sessions)
        {
            var labels = $"node_id=\"{nodeLabel}\",event_session_id=\"{session.EventSessionId:D}\"";
            AppendSample(sb, name, labels, selector(session));
        }
    }

    private static void AppendMetricHeader(StringBuilder sb, string name, string help, string type)
    {
        sb.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n');
        sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
    }

    private static void AppendSample(StringBuilder sb, string name, string labels, double value)
    {
        sb.Append(name)
            .Append('{').Append(labels).Append("} ")
            .Append(value.ToString("G17", CultureInfo.InvariantCulture))
            .Append('\n');
    }
}
