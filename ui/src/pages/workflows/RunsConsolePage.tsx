import { useEffect, useMemo, useState } from 'react';
import { AllCommunityModule, ModuleRegistry, themeQuartz, type ColDef } from 'ag-grid-community';
import { AgGridReact } from 'ag-grid-react';
import { fetchJson, fetchText, type WorkflowRunDto } from '../../api/client';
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

export function RunsConsolePage() {
  const [runs, setRuns] = useState<WorkflowRunDto[]>([]);
  const [selected, setSelected] = useState<WorkflowRunDto | null>(null);
  const [logText, setLogText] = useState('');
  const [quickFilter, setQuickFilter] = useState('');

  async function loadRuns() {
    setRuns(await fetchJson<WorkflowRunDto[]>('/api/runs'));
  }

  async function selectRun(id: string) {
    setSelected(await fetchJson<WorkflowRunDto>(`/api/runs/${id}`));
    setLogText('');
  }

  async function loadStepLog(runId: string, stepRunId: string) {
    setLogText(await fetchText(`/api/runs/${runId}/steps/${stepRunId}/logs`));
  }

  async function rerunWorkflow(workflowId: string) {
    await fetchJson(`/api/workflows/${workflowId}/runs`, {
      method: 'POST',
      body: JSON.stringify({ triggeredBy: 'ui-rerun' }),
    });
    await loadRuns();
  }

  useEffect(() => {
    void loadRuns();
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

  return (
    <div>
      <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
        <h2 style={{ margin: 0 }}>Runs Console</h2>
        <div className="row">
          <input
            placeholder="Quick search runs..."
            style={{ width: 260 }}
            value={quickFilter}
            onChange={(e) => setQuickFilter(e.target.value)}
          />
          <button className="secondary" onClick={() => void loadRuns()}>Refresh</button>
        </div>
      </div>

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

      {selected && (
        <div className="card">
          <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
            <h3 style={{ margin: 0 }}>Run Details: <code>{selected.id}</code></h3>
            <button onClick={() => void rerunWorkflow(selected.workflowId)}>Rerun Workflow</button>
          </div>
          <table>
            <thead>
              <tr>
                <th>Step Key</th>
                <th>Status</th>
                <th>Start Time</th>
                <th>End Time</th>
                <th>Duration</th>
                <th>Exit Code</th>
                <th>Log Chunks</th>
                <th>Logs</th>
              </tr>
            </thead>
            <tbody>
              {(selected.stepRuns ?? []).map((sr) => (
                <tr key={sr.id}>
                  <td>{sr.stepKey}</td>
                  <td><StatusBadge label={sr.status} /></td>
                  <td>{formatTime(sr.startedAtUtc)}</td>
                  <td>{formatTime(sr.completedAtUtc)}</td>
                  <td>{formatDuration(sr.startedAtUtc, sr.completedAtUtc)}</td>
                  <td>{sr.exitCode ?? '—'}</td>
                  <td>{sr.logChunkCount}</td>
                  <td><button className="secondary" onClick={() => void loadStepLog(selected.id, sr.id)}>View Logs</button></td>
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
