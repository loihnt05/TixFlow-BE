use std::{
    collections::BTreeMap,
    fs::File,
    io::BufWriter,
    path::PathBuf,
    sync::{
        atomic::{AtomicU64, AtomicUsize, Ordering},
        Arc, Mutex,
    },
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use clap::{Parser, ValueEnum};
use futures::stream::{self, StreamExt};
use rand::Rng;
use reqwest::header::{HeaderMap, HeaderValue};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, ValueEnum, Serialize)]
#[serde(rename_all = "kebab-case")]
enum TargetKind {
    /// Koopmans (2024) upstream Rust waitingroom-http nodes (/int JSON protocol)
    RustDirect,
    /// TixFlow DVWR .NET 8 TixFlow.WaitingRoom.Node cluster (/cluster/* JSON protocol)
    TixflowNode,
}

#[derive(Debug, Parser)]
#[command(name = "dvwr-load-harness")]
#[command(about = "Cross-implementation async load harness for Rust waitingroom-http vs TixFlow.WaitingRoom.Node")]
struct Cli {
    /// Target engine protocol
    #[arg(long, value_enum)]
    target: TargetKind,

    /// Comma-separated list of node base URLs (e.g. http://127.0.0.1:8001,http://127.0.0.1:8002)
    #[arg(long, value_delimiter = ',')]
    nodes: Vec<String>,

    /// Total simulated users to drain through the waiting room
    #[arg(long, default_value_t = 5000)]
    users: usize,

    /// Maximum concurrent active users in flight
    #[arg(long, default_value_t = 500)]
    concurrency: usize,

    /// Number of staggered wave launchers (Koopmans stresser uses 5 batches staggered by 1s)
    #[arg(long, default_value_t = 5)]
    batches: usize,

    /// Delay in ms between launching successive batches
    #[arg(long, default_value_t = 1000)]
    batch_stagger_ms: u64,

    /// EventSessionId UUID for tixflow-node target (auto-generated if omitted)
    #[arg(long)]
    session_id: Option<String>,

    /// DesiredUserCount sent on Join for tixflow-node target
    #[arg(long)]
    desired_user_count: Option<i32>,

    /// Optional X-Cluster-Secret header value for tixflow-node target
    #[arg(long, default_value = "")]
    cluster_secret: String,

    /// Minimum sleep between check-ins (ms)
    #[arg(long, default_value_t = 50)]
    min_sleep_ms: u64,

    /// Maximum sleep cap between check-ins (ms)
    #[arg(long, default_value_t = 12000)]
    max_sleep_ms: u64,

    /// Request timeout (seconds)
    #[arg(long, default_value_t = 20)]
    request_timeout_secs: u64,

    /// Run label / index for reporting
    #[arg(long, default_value_t = 1)]
    run_index: usize,

    /// Optional path to write structured JSON report
    #[arg(long)]
    output: Option<PathBuf>,
}

// ============================================================================
// Upstream Rust waitingroom-http wire types (zegevlier/waitingroom)
// ============================================================================

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize, Serialize)]
enum RustTicketType {
    Normal,
    Drain,
    Skip,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
struct RustTicket {
    ticket_type: RustTicketType,
    identifier: u64,
    join_time: u128,
    next_refresh_time: u128,
    expiry_time: u128,
    node_id: usize,
    previous_position_estimate: usize,
    eviction_time: Option<u128>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
struct RustPass {
    identifier: u64,
    node_id: usize,
    queue_join_time: u128,
    pass_creation_time: u128,
    expiry_time: u128,
    eviction_time: u128,
}

#[derive(Debug, Clone, Serialize)]
enum RustInterfaceRequest {
    Join,
    CheckInTicket(RustTicket),
    Leave(RustTicket),
}

#[derive(Debug, Clone, Deserialize)]
enum RustInterfaceResponse {
    Join(RustTicket),
    CheckInTicket(usize, RustTicket),
    Leave(RustPass),
    #[allow(dead_code)]
    CheckInPass(Option<RustPass>),
    #[allow(dead_code)]
    Error(String),
}

// ============================================================================
// TixFlow.WaitingRoom.Node (.NET 8) wire types (/cluster/*)
// ============================================================================

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct TixJoinRequest {
    event_session_id: String,
    subject: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    desired_user_count: Option<i32>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct TixJoinResponse {
    node_id: u32,
    #[allow(dead_code)]
    queue_id: String,
    #[allow(dead_code)]
    status: String,
    fast_path_granted: bool,
    signed_ticket: Option<String>,
    #[allow(dead_code)]
    signed_pass: Option<String>,
    join_time_ms: i64,
    next_refresh_time_ms: i64,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct TixCheckInRequest {
    signed_ticket: String,
    event_session_id: String,
    subject: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct TixCheckInResponse {
    node_id: u32,
    signed_ticket: String,
    next_refresh_time_ms: i64,
    can_leave: bool,
    requeued_on_failover: bool,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct TixLeaveRequest {
    signed_ticket: String,
    event_session_id: String,
    subject: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct TixLeaveResponse {
    #[allow(dead_code)]
    node_id: u32,
    queue_join_time_ms: i64,
    eviction_time_ms: i64,
    pass_creation_time_ms: i64,
}

// ============================================================================
// Benchmark records & Kendall-Tau computation
// ============================================================================

#[derive(Debug, Clone)]
struct UserOutcome {
    join_time_ms: u64,
    eviction_time_ms: u64,
    leave_time_ms: u64,
    wall_wait_ms: u64,
}

#[derive(Debug, Serialize)]
struct BenchmarkReport {
    target: TargetKind,
    node_count: usize,
    run_index: usize,
    total_users: usize,
    max_concurrency: usize,
    batches: usize,
    completed_users: usize,
    failed_users: usize,
    fast_path_users: usize,
    total_http_requests: u64,
    retries: u64,
    requeues: u64,
    elapsed_seconds: f64,
    throughput_users_per_sec: f64,
    requests_per_sec: f64,
    kendall_tau_eviction_strict: f64,
    kendall_tau_eviction_koopmans: f64,
    kendall_tau_e2e_strict: f64,
    kendall_tau_e2e_koopmans: f64,
    wait_ms_mean: f64,
    wait_ms_p50: f64,
    wait_ms_p95: f64,
    wait_ms_p99: f64,
    req_latency_ms_mean: f64,
    req_latency_ms_p50: f64,
    req_latency_ms_p95: f64,
    req_latency_ms_p99: f64,
    req_latency_ms_max: f64,
    per_node_joins: BTreeMap<String, usize>,
}

struct SharedState {
    target: TargetKind,
    nodes: Vec<(u64, String)>, // (node_id, base_url)
    node_map: BTreeMap<u64, String>,
    client: reqwest::Client,
    session_id: String,
    desired_user_count: Option<i32>,
    min_sleep_ms: u64,
    max_sleep_ms: u64,
    total_requests: AtomicU64,
    retries: AtomicU64,
    requeues: AtomicU64,
    failed_users: AtomicUsize,
    fast_path_users: AtomicUsize,
    outcomes: Mutex<Vec<UserOutcome>>,
    req_latencies_us: Mutex<Vec<u64>>,
    per_node_joins: Mutex<BTreeMap<String, usize>>,
}

fn now_unix_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}

fn compute_sleep_duration(next_refresh_ms: u64, min_ms: u64, max_ms: u64) -> Duration {
    let now = now_unix_ms();
    let delta = next_refresh_ms.saturating_sub(now);
    let clamped = delta.clamp(min_ms, max_ms);
    Duration::from_millis(clamped)
}

fn parse_node_entry(raw: &str, idx: usize) -> (u64, String) {
    let trimmed = raw.trim().trim_end_matches('/').to_string();
    // Support explicit "id=url" format or infer from port (for rust-direct where node_id == port)
    if let Some((id_str, url)) = trimmed.split_once('=') {
        if let Ok(id) = id_str.parse::<u64>() {
            return (id, url.trim_end_matches('/').to_string());
        }
    }
    if let Some(port_str) = trimmed.rsplit(':').next() {
        let port_digits: String = port_str.chars().take_while(|c| c.is_ascii_digit()).collect();
        if let Ok(port) = port_digits.parse::<u64>() {
            return (port, trimmed);
        }
    }
    ((idx + 1) as u64, trimmed)
}

/// Computes both (strict_inversion_tau, koopmans_tie_sensitive_tau) over paired rankings (x, y).
/// - `strict_inversion_tau` matches TixFlow.Application.KendallTauFairness:
///   counts pairs (i, j) where (x[i] < x[j] && y[i] > y[j]) || (x[i] > x[j] && y[i] < y[j]).
/// - `koopmans_tie_sensitive_tau` matches zegevlier/waitingroom/kendall-tau:
///   counts pairs (i, j) where x[i].cmp(&x[j]) != y[i].cmp(&y[j]).
fn compute_normalised_kendall_tau(x: &[u64], y: &[u64]) -> (f64, f64) {
    assert_eq!(x.len(), y.len());
    let n = x.len();
    if n < 2 {
        return (0.0, 0.0);
    }

    let mut strict_discordant: u64 = 0;
    let mut koopmans_discordant: u64 = 0;

    for i in 0..n {
        let xi = x[i];
        let yi = y[i];
        for j in (i + 1)..n {
            let cx = xi.cmp(&x[j]);
            let cy = yi.cmp(&y[j]);
            if cx != cy {
                koopmans_discordant += 1;
                if cx != std::cmp::Ordering::Equal && cy != std::cmp::Ordering::Equal {
                    strict_discordant += 1;
                }
            }
        }
    }

    let total_pairs = (n as f64) * ((n - 1) as f64) / 2.0;
    (
        (strict_discordant as f64) / total_pairs,
        (koopmans_discordant as f64) / total_pairs,
    )
}

fn percentile_from_sorted(sorted: &[u64], pct: f64) -> f64 {
    if sorted.is_empty() {
        return 0.0;
    }
    let idx = ((pct / 100.0) * ((sorted.len() - 1) as f64)).round() as usize;
    sorted[idx.min(sorted.len() - 1)] as f64
}

async fn post_json_timed<Req: Serialize, Resp: for<'de> Deserialize<'de>>(
    state: &SharedState,
    url: &str,
    body: &Req,
) -> Result<Resp, String> {
    let t0 = Instant::now();
    state.total_requests.fetch_add(1, Ordering::Relaxed);
    let resp = state
        .client
        .post(url)
        .json(body)
        .send()
        .await
        .map_err(|e| format!("http error: {e}"))?;
    let status = resp.status();
    if !status.is_success() {
        let text = resp.text().await.unwrap_or_default();
        return Err(format!("status {status}: {text}"));
    }
    let parsed = resp
        .json::<Resp>()
        .await
        .map_err(|e| format!("json decode error: {e}"))?;
    let elapsed_us = t0.elapsed().as_micros() as u64;
    state.req_latencies_us.lock().unwrap().push(elapsed_us);
    Ok(parsed)
}

fn pick_random_node(state: &SharedState) -> (u64, String) {
    let mut rng = rand::thread_rng();
    let idx = rng.gen_range(0..state.nodes.len());
    state.nodes[idx].clone()
}

fn resolve_sticky_node(state: &SharedState, node_id: u64) -> String {
    if let Some(url) = state.node_map.get(&node_id) {
        url.clone()
    } else {
        pick_random_node(state).1
    }
}

async fn run_rust_direct_user(state: Arc<SharedState>, _user_idx: usize) {
    let user_start = Instant::now();
    let mut attempts = 0usize;

    // 1. Join on a random node
    let mut ticket = loop {
        let (node_id, base_url) = pick_random_node(&state);
        let url = format!("{base_url}/int");
        match post_json_timed::<_, RustInterfaceResponse>(&state, &url, &RustInterfaceRequest::Join)
            .await
        {
            Ok(RustInterfaceResponse::Join(t)) => {
                *state
                    .per_node_joins
                    .lock()
                    .unwrap()
                    .entry(format!("node-{node_id}"))
                    .or_insert(0) += 1;
                break t;
            }
            Ok(RustInterfaceResponse::Error(_)) | Ok(_) | Err(_) => {
                attempts += 1;
                state.retries.fetch_add(1, Ordering::Relaxed);
                if attempts > 15 {
                    state.failed_users.fetch_add(1, Ordering::Relaxed);
                    return;
                }
                tokio::time::sleep(Duration::from_millis(150)).await;
            }
        }
    };

    // 2. Refresh / Check-in loop until position == 0, then Leave
    let mut loop_errors = 0usize;
    loop {
        tokio::time::sleep(compute_sleep_duration(
            ticket.next_refresh_time as u64,
            state.min_sleep_ms,
            state.max_sleep_ms,
        ))
        .await;

        let target_base = resolve_sticky_node(&state, ticket.node_id as u64);
        let url = format!("{target_base}/int");
        match post_json_timed::<_, RustInterfaceResponse>(
            &state,
            &url,
            &RustInterfaceRequest::CheckInTicket(ticket.clone()),
        )
        .await
        {
            Ok(RustInterfaceResponse::CheckInTicket(pos, new_ticket)) => {
                ticket = new_ticket;
                if pos == 0 {
                    let leave_base = resolve_sticky_node(&state, ticket.node_id as u64);
                    let leave_url = format!("{leave_base}/int");
                    match post_json_timed::<_, RustInterfaceResponse>(
                        &state,
                        &leave_url,
                        &RustInterfaceRequest::Leave(ticket.clone()),
                    )
                    .await
                    {
                        Ok(RustInterfaceResponse::Leave(pass)) => {
                            let outcome = UserOutcome {
                                join_time_ms: pass.queue_join_time as u64,
                                eviction_time_ms: pass.eviction_time as u64,
                                leave_time_ms: pass.pass_creation_time as u64,
                                wall_wait_ms: user_start.elapsed().as_millis() as u64,
                            };
                            state.outcomes.lock().unwrap().push(outcome);
                            return;
                        }
                        Ok(RustInterfaceResponse::Error(_)) | Ok(_) | Err(_) => {
                            loop_errors += 1;
                            state.retries.fetch_add(1, Ordering::Relaxed);
                            if loop_errors > 20 {
                                state.failed_users.fetch_add(1, Ordering::Relaxed);
                                return;
                            }
                            tokio::time::sleep(Duration::from_millis(200)).await;
                        }
                    }
                }
            }
            Ok(RustInterfaceResponse::Error(_)) => {
                // Ticket expired or lost; re-join
                loop_errors += 1;
                state.requeues.fetch_add(1, Ordering::Relaxed);
                if loop_errors > 20 {
                    state.failed_users.fetch_add(1, Ordering::Relaxed);
                    return;
                }
                let (_, base_url) = pick_random_node(&state);
                let join_url = format!("{base_url}/int");
                if let Ok(RustInterfaceResponse::Join(t)) = post_json_timed::<_, RustInterfaceResponse>(
                    &state,
                    &join_url,
                    &RustInterfaceRequest::Join,
                )
                .await
                {
                    ticket = t;
                }
            }
            Ok(_) | Err(_) => {
                loop_errors += 1;
                state.retries.fetch_add(1, Ordering::Relaxed);
                if loop_errors > 20 {
                    state.failed_users.fetch_add(1, Ordering::Relaxed);
                    return;
                }
                tokio::time::sleep(Duration::from_millis(200)).await;
            }
        }
    }
}

async fn run_tixflow_user(state: Arc<SharedState>, user_idx: usize) {
    let user_start = Instant::now();
    let subject = format!("bench-user-{user_idx:06}");
    let mut attempts = 0usize;

    // 1. Join on a random node
    let join_resp = loop {
        let (node_id, base_url) = pick_random_node(&state);
        let url = format!("{base_url}/cluster/join");
        let body = TixJoinRequest {
            event_session_id: state.session_id.clone(),
            subject: subject.clone(),
            desired_user_count: state.desired_user_count,
        };
        match post_json_timed::<_, TixJoinResponse>(&state, &url, &body).await {
            Ok(resp) => {
                *state
                    .per_node_joins
                    .lock()
                    .unwrap()
                    .entry(format!("node-{node_id}"))
                    .or_insert(0) += 1;
                break resp;
            }
            Err(_) => {
                attempts += 1;
                state.retries.fetch_add(1, Ordering::Relaxed);
                if attempts > 15 {
                    state.failed_users.fetch_add(1, Ordering::Relaxed);
                    return;
                }
                tokio::time::sleep(Duration::from_millis(150)).await;
            }
        }
    };

    if join_resp.fast_path_granted {
        state.fast_path_users.fetch_add(1, Ordering::Relaxed);
        let join_ms = join_resp.join_time_ms.max(0) as u64;
        state.outcomes.lock().unwrap().push(UserOutcome {
            join_time_ms: join_ms,
            eviction_time_ms: join_ms,
            leave_time_ms: join_ms,
            wall_wait_ms: user_start.elapsed().as_millis() as u64,
        });
        return;
    }

    let mut current_node_id = join_resp.node_id as u64;
    let mut signed_ticket = match join_resp.signed_ticket {
        Some(t) => t,
        None => {
            state.failed_users.fetch_add(1, Ordering::Relaxed);
            return;
        }
    };
    let mut next_refresh_ms = join_resp.next_refresh_time_ms.max(0) as u64;

    // 2. Sticky check-in loop until CanLeave == true, then Leave
    let mut loop_errors = 0usize;
    loop {
        tokio::time::sleep(compute_sleep_duration(
            next_refresh_ms,
            state.min_sleep_ms,
            state.max_sleep_ms,
        ))
        .await;

        let target_base = resolve_sticky_node(&state, current_node_id);
        let checkin_url = format!("{target_base}/cluster/checkin");
        let checkin_body = TixCheckInRequest {
            signed_ticket: signed_ticket.clone(),
            event_session_id: state.session_id.clone(),
            subject: subject.clone(),
        };

        match post_json_timed::<_, TixCheckInResponse>(&state, &checkin_url, &checkin_body).await {
            Ok(resp) => {
                current_node_id = resp.node_id as u64;
                signed_ticket = resp.signed_ticket;
                next_refresh_ms = resp.next_refresh_time_ms.max(0) as u64;
                if resp.requeued_on_failover {
                    state.requeues.fetch_add(1, Ordering::Relaxed);
                }

                if resp.can_leave {
                    let leave_base = resolve_sticky_node(&state, current_node_id);
                    let leave_url = format!("{leave_base}/cluster/leave");
                    let leave_body = TixLeaveRequest {
                        signed_ticket: signed_ticket.clone(),
                        event_session_id: state.session_id.clone(),
                        subject: subject.clone(),
                    };

                    match post_json_timed::<_, TixLeaveResponse>(&state, &leave_url, &leave_body)
                        .await
                    {
                        Ok(leave_resp) => {
                            let outcome = UserOutcome {
                                join_time_ms: leave_resp.queue_join_time_ms.max(0) as u64,
                                eviction_time_ms: leave_resp.eviction_time_ms.max(0) as u64,
                                leave_time_ms: leave_resp.pass_creation_time_ms.max(0) as u64,
                                wall_wait_ms: user_start.elapsed().as_millis() as u64,
                            };
                            state.outcomes.lock().unwrap().push(outcome);
                            return;
                        }
                        Err(_) => {
                            loop_errors += 1;
                            state.retries.fetch_add(1, Ordering::Relaxed);
                            if loop_errors > 20 {
                                state.failed_users.fetch_add(1, Ordering::Relaxed);
                                return;
                            }
                            tokio::time::sleep(Duration::from_millis(200)).await;
                        }
                    }
                }
            }
            Err(_) => {
                loop_errors += 1;
                state.retries.fetch_add(1, Ordering::Relaxed);
                if loop_errors > 20 {
                    state.failed_users.fetch_add(1, Ordering::Relaxed);
                    return;
                }
                // Failover to another random node preserving signed_ticket (JoinTimeMs intact!)
                let (fallback_id, _) = pick_random_node(&state);
                current_node_id = fallback_id;
                tokio::time::sleep(Duration::from_millis(200)).await;
            }
        }
    }
}

#[tokio::main]
async fn main() {
    let cli = Cli::parse();
    assert!(!cli.nodes.is_empty(), "--nodes must contain at least one URL");
    assert!(cli.users > 0, "--users must be > 0");
    assert!(cli.concurrency > 0, "--concurrency must be > 0");
    assert!(cli.batches > 0, "--batches must be > 0");

    let mut default_headers = HeaderMap::new();
    if !cli.cluster_secret.is_empty() {
        default_headers.insert(
            "X-Cluster-Secret",
            HeaderValue::from_str(&cli.cluster_secret).expect("valid header value"),
        );
    }

    let client = reqwest::Client::builder()
        .default_headers(default_headers)
        .pool_max_idle_per_host(128)
        .timeout(Duration::from_secs(cli.request_timeout_secs))
        .build()
        .expect("build reqwest client");

    let nodes: Vec<(u64, String)> = cli
        .nodes
        .iter()
        .enumerate()
        .map(|(i, raw)| parse_node_entry(raw, i))
        .collect();
    let mut node_map = BTreeMap::new();
    for (id, url) in &nodes {
        node_map.insert(*id, url.clone());
    }

    let session_id = cli
        .session_id
        .unwrap_or_else(|| uuid::Uuid::new_v4().to_string());

    let state = Arc::new(SharedState {
        target: cli.target,
        nodes,
        node_map,
        client,
        session_id,
        desired_user_count: cli.desired_user_count,
        min_sleep_ms: cli.min_sleep_ms,
        max_sleep_ms: cli.max_sleep_ms,
        total_requests: AtomicU64::new(0),
        retries: AtomicU64::new(0),
        requeues: AtomicU64::new(0),
        failed_users: AtomicUsize::new(0),
        fast_path_users: AtomicUsize::new(0),
        outcomes: Mutex::new(Vec::with_capacity(cli.users)),
        req_latencies_us: Mutex::new(Vec::with_capacity(cli.users * 4)),
        per_node_joins: Mutex::new(BTreeMap::new()),
    });

    let batch_count = cli.batches.min(cli.users);
    let base_users_per_batch = cli.users / batch_count;
    let remainder = cli.users % batch_count;
    let conc_per_batch = (cli.concurrency / batch_count).max(1);

    let start = Instant::now();
    let mut handles = Vec::with_capacity(batch_count);
    let mut next_user_idx = 0usize;

    for b in 0..batch_count {
        let count = base_users_per_batch + usize::from(b < remainder);
        let range_start = next_user_idx;
        let range_end = next_user_idx + count;
        next_user_idx = range_end;

        let st = Arc::clone(&state);
        handles.push(tokio::spawn(async move {
            stream::iter(range_start..range_end)
                .map(|user_idx| {
                    let st_inner = Arc::clone(&st);
                    async move {
                        match st_inner.target {
                            TargetKind::RustDirect => run_rust_direct_user(st_inner, user_idx).await,
                            TargetKind::TixflowNode => run_tixflow_user(st_inner, user_idx).await,
                        }
                    }
                })
                .buffer_unordered(conc_per_batch)
                .collect::<Vec<_>>()
                .await;
        }));

        if b + 1 < batch_count && cli.batch_stagger_ms > 0 {
            tokio::time::sleep(Duration::from_millis(cli.batch_stagger_ms)).await;
        }
    }

    futures::future::join_all(handles).await;
    let elapsed_seconds = start.elapsed().as_secs_f64();

    let outcomes = state.outcomes.lock().unwrap().clone();
    let mut req_latencies_us = state.req_latencies_us.lock().unwrap().clone();
    req_latencies_us.sort_unstable();

    let mut wait_times_ms: Vec<u64> = outcomes.iter().map(|o| o.wall_wait_ms).collect();
    wait_times_ms.sort_unstable();

    let joins: Vec<u64> = outcomes.iter().map(|o| o.join_time_ms).collect();
    let evictions: Vec<u64> = outcomes.iter().map(|o| o.eviction_time_ms).collect();
    let leaves: Vec<u64> = outcomes.iter().map(|o| o.leave_time_ms).collect();

    let (tau_evict_strict, tau_evict_koopmans) = compute_normalised_kendall_tau(&joins, &evictions);
    let (tau_e2e_strict, tau_e2e_koopmans) = compute_normalised_kendall_tau(&joins, &leaves);

    let completed_users = outcomes.len();
    let total_reqs = state.total_requests.load(Ordering::Relaxed);
    let wait_mean = if wait_times_ms.is_empty() {
        0.0
    } else {
        (wait_times_ms.iter().sum::<u64>() as f64) / (wait_times_ms.len() as f64)
    };
    let req_mean_ms = if req_latencies_us.is_empty() {
        0.0
    } else {
        (req_latencies_us.iter().sum::<u64>() as f64) / (req_latencies_us.len() as f64) / 1000.0
    };

    let report = BenchmarkReport {
        target: cli.target,
        node_count: state.nodes.len(),
        run_index: cli.run_index,
        total_users: cli.users,
        max_concurrency: cli.concurrency,
        batches: batch_count,
        completed_users,
        failed_users: state.failed_users.load(Ordering::Relaxed),
        fast_path_users: state.fast_path_users.load(Ordering::Relaxed),
        total_http_requests: total_reqs,
        retries: state.retries.load(Ordering::Relaxed),
        requeues: state.requeues.load(Ordering::Relaxed),
        elapsed_seconds,
        throughput_users_per_sec: (completed_users as f64) / elapsed_seconds.max(1e-9),
        requests_per_sec: (total_reqs as f64) / elapsed_seconds.max(1e-9),
        kendall_tau_eviction_strict: tau_evict_strict,
        kendall_tau_eviction_koopmans: tau_evict_koopmans,
        kendall_tau_e2e_strict: tau_e2e_strict,
        kendall_tau_e2e_koopmans: tau_e2e_koopmans,
        wait_ms_mean: wait_mean,
        wait_ms_p50: percentile_from_sorted(&wait_times_ms, 50.0),
        wait_ms_p95: percentile_from_sorted(&wait_times_ms, 95.0),
        wait_ms_p99: percentile_from_sorted(&wait_times_ms, 99.0),
        req_latency_ms_mean: req_mean_ms,
        req_latency_ms_p50: percentile_from_sorted(&req_latencies_us, 50.0) / 1000.0,
        req_latency_ms_p95: percentile_from_sorted(&req_latencies_us, 95.0) / 1000.0,
        req_latency_ms_p99: percentile_from_sorted(&req_latencies_us, 99.0) / 1000.0,
        req_latency_ms_max: (*req_latencies_us.last().unwrap_or(&0) as f64) / 1000.0,
        per_node_joins: state.per_node_joins.lock().unwrap().clone(),
    };

    if let Some(out_path) = cli.output {
        if let Some(parent) = out_path.parent() {
            if !parent.as_os_str().is_empty() {
                std::fs::create_dir_all(parent).expect("create output directory");
            }
        }
        let file = File::create(&out_path).expect("create report file");
        serde_json::to_writer_pretty(BufWriter::new(file), &report).expect("write report json");
    }

    println!("{}", serde_json::to_string_pretty(&report).unwrap());
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn kendall_tau_matches_wikipedia_and_tie_semantics() {
        let x = vec![1, 2, 3, 4, 5];
        let y = vec![3, 4, 1, 2, 5];
        let (strict, koopmans) = compute_normalised_kendall_tau(&x, &y);
        assert!((strict - 0.4).abs() < 1e-12);
        assert!((koopmans - 0.4).abs() < 1e-12);

        // Tie in y while x strictly increases: strict = 0.0, koopmans > 0.0
        let tx = vec![10, 20, 30];
        let ty = vec![100, 100, 200];
        let (strict_tie, koopmans_tie) = compute_normalised_kendall_tau(&tx, &ty);
        assert_eq!(strict_tie, 0.0);
        assert!((koopmans_tie - (1.0 / 3.0)).abs() < 1e-12);
    }

    #[test]
    fn parse_node_entry_extracts_explicit_id_and_port() {
        assert_eq!(
            parse_node_entry("1=http://127.0.0.1:5201/", 0),
            (1, "http://127.0.0.1:5201".to_string())
        );
        assert_eq!(
            parse_node_entry("http://127.0.0.1:8003", 2),
            (8003, "http://127.0.0.1:8003".to_string())
        );
    }
}
