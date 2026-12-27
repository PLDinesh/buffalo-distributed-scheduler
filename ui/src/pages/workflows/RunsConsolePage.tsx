import { useEffect, useMemo, useState } from 'react';
import { AllCommunityModule, ModuleRegistry, themeQuartz, type ColDef } from 'ag-grid-community';
import { AgGridReact } from 'ag-grid-react';
import { fetchJson, fetchText, type WorkflowRunDto } from '../../api/client';
import { useAuth } from '../../auth/AuthContext';
import { StatusBadge } from '../../components/StatusBadge';

ModuleRegistry.registerModules([AllCommunityModule]);

function formatDuration(start?: string, end?: string): string {
  if (!start || !end) return '—';
  const ms = new Date(end).getTime() - new Date(start).getTime();
  if (Number.isNaN(ms) || ms < 0) return '—';
  if (ms < 1000) return `${ms} ms`;
  const sec = Math.floor(ms / 1000);
  const min = Math.floor(sec / 60);
  return min > 0 ? `${min}m ${sec % 60}s` : `${(ms / 1000).toFixed(1)}s`;
}

function formatTime(iso?: string): string {
  if (!iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString();
}

interface ForecastItem {
  scheduleId: string;
  scheduleName: string;
  workflowId: string;
  workflowKey: string;
  workflowName: string;
  triggerType: string;
  nextRunUtc: string;
}

export function RunsConsolePage() {
  const { hasRole } = useAuth();
  const canOperate = hasRole('Admin') || hasRole('Operator');
  const [runs, setRuns] = useState<WorkflowRunDto[]>([]);
  const [forecast, setForecast] = useState<ForecastItem[]>([]);
  const [activeTab, setActiveTab] = useState<'runs' | 'timeline' | 'forecast'>('runs');
  const [selected, setSelected] = useState<WorkflowRunDto | null>(null);
  const [logText, setLogText] = useState('');
  const [quickFilter, setQuickFilter] = useState('');
  const [actionError, setActionError] = useState('');

  async function loadRuns() {
    setRuns(await fetchJson<WorkflowRunDto[]>('/api/runs'));
  }

  async function loadForecast() {
    setForecast(await fetchJson<ForecastItem[]>('/api/schedules/forecast?hours=48'));
  }

  async function selectRun(id: string) {
    setActionError('');
    setSelected(await fetchJson<WorkflowRunDto>(`/api/runs/${id}`));
    setLogText('');
  }

  async function loadStepLog(runId: string, stepRunId: string) {
    setLogText(await fetchText(`/api/runs/${runId}/steps/${stepRunId}/logs`));
  }

  async function rerunWorkflow(workflowId: string) {
    setActionError('');
    try {
      await fetchJson(`/api/workflows/${workflowId}/runs`, {
        method: 'POST',
        body: JSON.stringify({ triggeredBy: 'ui-rerun' }),
      });
      await loadRuns();
    } catch (e) {
      setActionError(String(e));
    }
  }

  async function cancelRun(runId: string) {
    setActionError('');
    try {
      await fetchJson(`/api/runs/${runId}/cancel`, { method: 'POST' });
      await selectRun(runId);
      await loadRuns();
    } catch (e) {
      setActionError(String(e));
    }
  }

  async function retryStep(runId: string, stepRunId: string) {
    setActionError('');
    try {
      await fetchJson(`/api/runs/${runId}/steps/${stepRunId}/retry`, { method: 'POST' });
      await selectRun(runId);
      await loadRuns();
    } catch (e) {
      setActionError(String(e));
    }
  }

  async function overrideStepStatus(runId: string, stepRunId: string, status: string) {
    setActionError('');
    try {
      await fetchJson(`/api/runs/${runId}/steps/${stepRunId}/override-status`, {
        method: 'POST',
        body: JSON.stringify({ status, reason: 'Manual override from Runs Console' }),
      });
      await selectRun(runId);
      await loadRuns();
    } catch (e) {
      setActionError(String(e));
    }
  }

  useEffect(() => {
    let active = true;
    void Promise.all([
      fetchJson<WorkflowRunDto[]>('/api/runs'),
      fetchJson<ForecastItem[]>('/api/schedules/forecast?hours=48'),
    ]).then(([r, f]) => {
      if (!active) return;
      setRuns(r);
      setForecast(f);
    });
    return () => { active = false; };
  }, []);

  const columnDefs = useMemo<ColDef<WorkflowRunDto>[]>(
    () => [
      {
        headerName: 'Run ID',
        field: 'id',
        width: 120,
        valueFormatter: (p) => (p.value ? String(p.value).slice(0, 8) : ''),
      },
      { headerName: 'Workflow', field: 'workflowName', minWidth: 180, flex: 1 },
      { headerName: 'Key', field: 'workflowKey', width: 170 },
      { headerName: 'Ver', field: 'workflowVersion', width: 80, valueFormatter: (p) => `v${p.value ?? ''}` },
      { headerName: 'Trigger', field: 'triggerType', width: 130 },
      { headerName: 'By', field: 'triggeredBy', width: 110 },
      {
        headerName: 'Status',
        field: 'status',
        width: 130,
        cellRenderer: (p: { value: string }) => <StatusBadge label={p.value ?? ''} />,
      },
      {
        headerName: 'SLA',
        field: 'slaStatus',
        width: 115,
        cellRenderer: (p: { value?: string }) =>
          p.value && p.value !== 'None' ? <StatusBadge label={p.value} /> : <span>—</span>,
      },
      {
        headerName: 'Queued At',
        field: 'queuedAtUtc',
        width: 185,
        valueFormatter: (p) => formatTime(p.value),
      },
      {
        headerName: 'Start Time',
        field: 'startedAtUtc',
        width: 185,
        valueFormatter: (p) => formatTime(p.value),
      },
      {
        headerName: 'End Time',
        field: 'completedAtUtc',
        width: 185,
        valueFormatter: (p) => formatTime(p.value),
      },
      {
        headerName: 'Duration',
        colId: 'duration',
        width: 110,
        valueGetter: (p) => formatDuration(p.data?.startedAtUtc, p.data?.completedAtUtc),
      },
    ],
    [],
  );

  const defaultColDef = useMemo<ColDef>(
    () => ({
      sortable: true,
      filter: true,
      floatingFilter: true,
      resizable: true,
    }),
    [],
  );

  const timelineBounds = useMemo(() => {
    const dated = runs.filter((r) => r.startedAtUtc).slice(0, 25);
    if (dated.length === 0) return { min: 0, span: 1, items: [] as WorkflowRunDto[] };
    const min = Math.min(...dated.map((r) => new Date(r.startedAtUtc!).getTime()));
    const max = Math.max(...dated.map((r) => new Date(r.completedAtUtc ?? r.startedAtUtc!).getTime()));
    return { min, span: Math.max(1000, max - min), items: dated };
  }, [runs]);

  return (
    <div>
      <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
        <div className="row">
          <h2 style={{ margin: 0 }}>Runs Console</h2>
          <button className={activeTab === 'runs' ? '' : 'secondary'} onClick={() => setActiveTab('runs')}>Runs</button>
          <button className={activeTab === 'timeline' ? '' : 'secondary'} onClick={() => setActiveTab('timeline')}>Timeline</button>
          <button className={activeTab === 'forecast' ? '' : 'secondary'} onClick={() => { setActiveTab('forecast'); void loadForecast(); }}>Forecast (48h)</button>
        </div>
        <div className="row">
          <input
            placeholder="Quick search runs..."
            style={{ width: 260 }}
            value={quickFilter}
            onChange={(e) => setQuickFilter(e.target.value)}
          />
          <button className="secondary" onClick={() => { void loadRuns(); void loadForecast(); }}>Refresh</button>
        </div>
      </div>

      {activeTab === 'runs' && (
      <div className="card" style={{ padding: '0.75rem' }}>
        <div style={{ height: 420, width: '100%' }}>
          <AgGridReact<WorkflowRunDto>
            theme={themeQuartz}
            rowData={runs}
            columnDefs={columnDefs}
            defaultColDef={defaultColDef}
            quickFilterText={quickFilter}
            pagination
            paginationPageSize={20}
            onRowClicked={(e) => {
              if (e.data) void selectRun(e.data.id);
            }}
          />
        </div>
      </div>
      )}

      {activeTab === 'timeline' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>Recent Run Timeline</h3>
          {timelineBounds.items.map((r) => {
            const startMs = new Date(r.startedAtUtc!).getTime();
            const endMs = r.completedAtUtc ? new Date(r.completedAtUtc).getTime() : startMs + 1000;
            const leftPct = ((startMs - timelineBounds.min) / timelineBounds.span) * 100;
            const widthPct = Math.max(1.5, ((endMs - startMs) / timelineBounds.span) * 100);
            const barColor = r.status === 'Succeeded' ? '#10b981' : r.status === 'Failed' ? '#ef4444' : r.status === 'Cancelled' ? '#6b7280' : '#f59e0b';
            return (
              <div key={r.id} style={{ display: 'flex', alignItems: 'center', gap: '0.75rem', marginBottom: '0.45rem', cursor: 'pointer' }} onClick={() => void selectRun(r.id)}>
                <div style={{ width: 200, fontSize: '0.8rem', whiteSpace: 'nowrap', overflow: 'hidden', textOverflow: 'ellipsis' }}>
                  <strong>{r.workflowKey}</strong> <span style={{ color: '#6b7280' }}>({r.id.slice(0, 6)})</span>
                </div>
                <div style={{ flex: 1, background: '#f1f5f9', height: 18, borderRadius: 4, position: 'relative' }}>
                  <div
                    title={`${r.status} | ${formatDuration(r.startedAtUtc, r.completedAtUtc)}`}
                    style={{ position: 'absolute', left: `${leftPct}%`, width: `${Math.min(100 - leftPct, widthPct)}%`, height: '100%', background: barColor, borderRadius: 4 }}
                  />
                </div>
                <div style={{ width: 70, fontSize: '0.75rem', textAlign: 'right' }}>{formatDuration(r.startedAtUtc, r.completedAtUtc)}</div>
              </div>
            );
          })}
          {timelineBounds.items.length === 0 && <p>No runs with start timestamps yet.</p>}
        </div>
      )}

      {activeTab === 'forecast' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>Upcoming Scheduled Runs (Next 48 Hours)</h3>
          <table>
            <thead><tr><th>Expected Time</th><th>Workflow</th><th>Schedule</th><th>Trigger</th></tr></thead>
            <tbody>
              {forecast.map((f, idx) => (
                <tr key={`${f.scheduleId}-${idx}`}>
                  <td>{formatTime(f.nextRunUtc)}</td>
                  <td><strong>{f.workflowName}</strong> ({f.workflowKey})</td>
                  <td>{f.scheduleName}</td>
                  <td>{f.triggerType}</td>
                </tr>
              ))}
              {forecast.length === 0 && <tr><td colSpan={4}>No scheduled runs in the next 48 hours.</td></tr>}
            </tbody>
          </table>
        </div>
      )}

      {selected && (
        <div className="card">
          <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
            <div className="row">
              <h3 style={{ margin: 0 }}>Run Details: <code>{selected.id}</code></h3>
              <StatusBadge label={selected.status} />
              {selected.slaStatus && selected.slaStatus !== 'None' && (
                <StatusBadge label={`SLA: ${selected.slaStatus}`} />
              )}
            </div>
            <div className="row">
              {canOperate && (selected.status === 'Running' || selected.status === 'Queued') && (
                <button className="danger" onClick={() => void cancelRun(selected.id)}>Cancel Run</button>
              )}
              {canOperate && (
                <button onClick={() => void rerunWorkflow(selected.workflowId)}>Rerun Workflow</button>
              )}
            </div>
          </div>
          {actionError && <div className="error-text" style={{ marginBottom: '0.5rem' }}>{actionError}</div>}
          <table>
            <thead>
              <tr>
                <th>Step Key</th>
                <th>Attempt</th>
                <th>Status</th>
                <th>Start Time</th>
                <th>End Time</th>
                <th>Duration</th>
                <th>Exit Code</th>
                <th>Log Chunks</th>
                <th>Actions</th>
              </tr>
            </thead>
            <tbody>
              {(selected.stepRuns ?? []).map((sr) => (
                <tr key={sr.id}>
                  <td>{sr.stepKey}</td>
                  <td>#{sr.attempt ?? 1}</td>
                  <td><StatusBadge label={sr.status} /></td>
                  <td>{formatTime(sr.startedAtUtc)}</td>
                  <td>{formatTime(sr.completedAtUtc)}</td>
                  <td>{formatDuration(sr.startedAtUtc, sr.completedAtUtc)}</td>
                  <td>{sr.exitCode ?? '—'}</td>
                  <td>{sr.logChunkCount}</td>
                  <td>
                    <div className="row">
                      <button className="secondary" onClick={() => void loadStepLog(selected.id, sr.id)}>Logs</button>
                      {canOperate && ['Failed', 'Cancelled'].includes(sr.status) && (
                        <button className="secondary" onClick={() => void retryStep(selected.id, sr.id)}>Retry</button>
                      )}
                      {canOperate && !['Succeeded'].includes(sr.status) && (
                        <button className="secondary" onClick={() => void overrideStepStatus(selected.id, sr.id, 'Succeeded')}>Mark OK</button>
                      )}
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
          {selected.variablesSnapshotJson && (
            <>
              <h4>Variable Snapshot</h4>
              <pre className="code-box">{selected.variablesSnapshotJson}</pre>
            </>
          )}
          {logText && (
            <>
              <h4>Reassembled Step Logs</h4>
              <pre className="code-box">{logText}</pre>
            </>
          )}
        </div>
      )}
    </div>
  );
}
