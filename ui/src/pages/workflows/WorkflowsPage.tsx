import { useCallback, useEffect, useState } from 'react';
import {
  fetchJson,
  type AgentDto,
  type AgentEnvironmentDto,
  type WorkflowDto,
} from '../../api/client';
import { useAuth } from '../../auth/AuthContext';
import { CodeEditor, type CodeLanguage } from '../../components/CodeEditor';
import { DagCanvas } from '../../components/DagCanvas';

interface EditableVariable {
  name: string;
  type: string;
  defaultValue?: string;
  formula?: string;
  required?: boolean;
  allowedValues?: string[];
  description?: string;
}

interface VersionEntry {
  id: string;
  key: string;
  version: number;
  isActive: boolean;
  isArchived: boolean;
  updatedAtUtc: string;
}

interface EditableStep {
  id: string;
  stepKey: string;
  name: string;
  stepType: string;
  joinCondition: string;
  onFailure: string;
  timeoutSeconds: number;
  isSoftDisabled: boolean;
  priority: number;
  retryPolicyJson: string;
  positionX: number;
  positionY: number;
  inputsJson: string;
  targetSelectorJson: string;
}

interface EditableEdge {
  dependsOnStepKey: string;
  stepKey: string;
  condition: string;
}

const STEP_TYPES = [
  'echo',
  'wait',
  'trigger_workflow',
  'python',
  'nodejs',
  'csharp',
  'powershell',
  'cmd',
  'bash',
  'shell',
  'database',
  'etl',
  'rules',
  'rest_api',
  'sftp',
  'ftp',
  's3',
  'azure_blob',
  'aws_lambda_invoke',
  'aws_sqs_publish',
  'azure_service_bus_publish',
  'pgp_encrypt',
  'pgp_decrypt',
  'zip_extract',
];

function safeParseJson<T>(raw: string | undefined, fallback: T): T {
  if (!raw) return fallback;
  try {
    return JSON.parse(raw) as T;
  } catch {
    return fallback;
  }
}

export function WorkflowsPage() {
  const { hasRole } = useAuth();
  const canEdit = hasRole('Admin') || hasRole('Operator');

  const [workflows, setWorkflows] = useState<WorkflowDto[]>([]);
  const [agents, setAgents] = useState<AgentDto[]>([]);
  const [environments, setEnvironments] = useState<AgentEnvironmentDto[]>([]);
  const [selected, setSelected] = useState<WorkflowDto | null>(null);
  const [editing, setEditing] = useState(false);
  const [isNew, setIsNew] = useState(false);

  // Editable state
  const [wfKey, setWfKey] = useState('');
  const [wfName, setWfName] = useState('');
  const [wfDesc, setWfDesc] = useState('');
  const [wfFolder, setWfFolder] = useState('/');
  const [wfTags, setWfTags] = useState('');
  const [slaMaxDuration, setSlaMaxDuration] = useState<string>('');
  const [slaDeadlineTime, setSlaDeadlineTime] = useState<string>('');
  const [slaWarningPct, setSlaWarningPct] = useState<number>(80);
  const [vars, setVars] = useState<EditableVariable[]>([]);
  const [folderFilter, setFolderFilter] = useState('');
  const [tagFilter, setTagFilter] = useState('');
  const [showArchived, setShowArchived] = useState(false);
  const [versions, setVersions] = useState<VersionEntry[]>([]);
  const [runModalWf, setRunModalWf] = useState<WorkflowDto | null>(null);
  const [runParams, setRunParams] = useState<Record<string, string>>({});
  const [steps, setSteps] = useState<EditableStep[]>([]);
  const [edges, setEdges] = useState<EditableEdge[]>([]);
  const [activeStepKey, setActiveStepKey] = useState<string>('');

  // Formula preview
  const [formulaPreview, setFormulaPreview] = useState<Record<number, string>>({});

  // Add dependency form
  const [newEdgeFrom, setNewEdgeFrom] = useState('');
  const [newEdgeTo, setNewEdgeTo] = useState('');
  const [newEdgeCond, setNewEdgeCond] = useState('on_success');

  // Schedule form
  const [schedName, setSchedName] = useState('');
  const [schedType, setSchedType] = useState('Cron');
  const [schedConfig, setSchedConfig] = useState('{"cron":"0 9 * * *","timeZoneId":"UTC"}');
  const [overlapPolicy, setOverlapPolicy] = useState('skip');

  const [message, setMessage] = useState('');
  const [error, setError] = useState('');

  const loadAll = useCallback(async () => {
    try {
      const params = new URLSearchParams();
      if (showArchived) params.set('includeArchived', 'true');
      if (folderFilter.trim()) params.set('folder', folderFilter.trim());
      if (tagFilter.trim()) params.set('tag', tagFilter.trim());
      const qs = params.toString() ? `?${params.toString()}` : '';

      const [wfs, ags, envs] = await Promise.all([
        fetchJson<WorkflowDto[]>(`/api/workflows${qs}`),
        fetchJson<AgentDto[]>('/api/agents'),
        fetchJson<AgentEnvironmentDto[]>('/api/environments'),
      ]);
      setWorkflows(wfs);
      setAgents(ags);
      setEnvironments(envs);
      if (wfs.length > 0 && !selected) {
        setSelected(wfs[0]);
      }
    } catch (e) {
      setError(String(e));
    }
  }, [selected, showArchived, folderFilter, tagFilter]);

  useEffect(() => {
    void loadAll();
  }, [loadAll]);

  useEffect(() => {
    if (!selected) {
      setVersions([]);
      return;
    }
    void fetchJson<VersionEntry[]>(`/api/workflows/by-key/${encodeURIComponent(selected.key)}/versions`)
      .then(setVersions)
      .catch(() => setVersions([]));
  }, [selected]);

  function startNewWorkflow() {
    setError('');
    setMessage('');
    setIsNew(true);
    setEditing(true);
    setWfKey('new-workflow');
    setWfName('New Workflow');
    setWfDesc('');
    setWfFolder('/');
    setWfTags('');
    setSlaMaxDuration('');
    setSlaDeadlineTime('');
    setSlaWarningPct(80);
    setVars([{ name: 'run_date', type: 'Date', defaultValue: '', formula: "biz_today('US_GENERAL')" }]);
    const firstStep: EditableStep = {
      id: 'temp-1',
      stepKey: 'step_1',
      name: 'Step 1',
      stepType: 'echo',
      joinCondition: 'all_succeeded',
      onFailure: 'abort',
      timeoutSeconds: 300,
      isSoftDisabled: false,
      priority: 50,
      retryPolicyJson: '{}',
      positionX: 140,
      positionY: 120,
      inputsJson: '{"message":"Hello"}',
      targetSelectorJson: '{"mode":"co-located"}',
    };
    setSteps([firstStep]);
    setEdges([]);
    setActiveStepKey('step_1');
    setFormulaPreview({});
  }

  function startEditWorkflow(wf: WorkflowDto) {
    setError('');
    setMessage('');
    setSelected(wf);
    setIsNew(false);
    setEditing(true);
    setWfKey(wf.key);
    setWfName(wf.name);
    setWfDesc(wf.description);
    setWfFolder(wf.folderPath ?? '/');
    setWfTags(safeParseJson<string[]>(wf.tagsJson, []).join(', '));
    setSlaMaxDuration(wf.slaMaxDurationMinutes ? String(wf.slaMaxDurationMinutes) : '');
    setSlaDeadlineTime(wf.slaDeadlineTime ?? '');
    setSlaWarningPct(wf.slaWarningPercent ?? 80);
    setVars(safeParseJson<EditableVariable[]>(wf.variablesJson, []));

    const idToKey = new Map(wf.steps.map((s) => [s.id, s.stepKey]));
    const mappedSteps: EditableStep[] = wf.steps.map((s, idx) => ({
      id: s.id,
      stepKey: s.stepKey,
      name: s.name,
      stepType: s.stepType,
      joinCondition: s.joinCondition,
      onFailure: s.onFailure,
      timeoutSeconds: s.timeoutSeconds,
      isSoftDisabled: Boolean(s.isSoftDisabled),
      priority: s.priority ?? 50,
      retryPolicyJson: s.retryPolicyJson ?? '{}',
      positionX: s.positionX && s.positionX > 0 ? s.positionX : 120 + idx * 200,
      positionY: s.positionY && s.positionY > 0 ? s.positionY : 120,
      inputsJson: s.inputsJson ?? '{}',
      targetSelectorJson: s.targetSelectorJson ?? '{}',
    }));

    const mappedEdges: EditableEdge[] = wf.dependencies
      .map((d) => ({
        dependsOnStepKey: idToKey.get(d.dependsOnStepId) ?? '',
        stepKey: idToKey.get(d.stepId) ?? '',
        condition: d.condition,
      }))
      .filter((e) => e.dependsOnStepKey && e.stepKey);

    setSteps(mappedSteps);
    setEdges(mappedEdges);
    setActiveStepKey(mappedSteps[0]?.stepKey ?? '');
    setFormulaPreview({});
  }

  async function saveWorkflow(saveAsNewVersion: boolean) {
    setError('');
    setMessage('');
    try {
      const tagsList = wfTags.split(',').map((t) => t.trim()).filter(Boolean);
      const payload = {
        key: wfKey,
        name: wfName,
        description: wfDesc,
        folderPath: wfFolder.trim() || '/',
        tagsJson: JSON.stringify(tagsList),
        slaMaxDurationMinutes: slaMaxDuration ? Number(slaMaxDuration) : null,
        slaDeadlineTime: slaDeadlineTime.trim() ? slaDeadlineTime.trim() : null,
        slaWarningPercent: slaWarningPct,
        variablesJson: JSON.stringify(vars),
        steps: steps.map((s) => ({
          stepKey: s.stepKey,
          name: s.name,
          stepType: s.stepType,
          targetSelectorJson: s.targetSelectorJson,
          inputsJson: s.inputsJson,
          retryPolicyJson: s.retryPolicyJson,
          timeoutSeconds: s.timeoutSeconds,
          isSoftDisabled: s.isSoftDisabled,
          priority: s.priority,
          onFailure: s.onFailure,
          joinCondition: s.joinCondition,
          positionX: s.positionX,
          positionY: s.positionY,
        })),
        dependencies: edges,
        saveAsNewVersion,
      };

      if (isNew || !selected) {
        const res = await fetchJson<{ id: string; key: string; version: number }>('/api/workflows', {
          method: 'POST',
          body: JSON.stringify(payload),
        });
        setMessage(`Created workflow ${res.key} v${res.version}`);
      } else {
        const res = await fetchJson<{ id: string; key: string; version: number }>(`/api/workflows/${selected.id}`, {
          method: 'PUT',
          body: JSON.stringify(payload),
        });
        setMessage(saveAsNewVersion ? `Saved new version ${res.key} v${res.version}` : `Updated ${res.key} v${res.version}`);
      }

      setEditing(false);
      setIsNew(false);
      const refreshed = await fetchJson<WorkflowDto[]>('/api/workflows');
      setWorkflows(refreshed);
      const updated = refreshed.find((w) => w.key === wfKey) ?? refreshed[0] ?? null;
      setSelected(updated);
    } catch (e) {
      setError(String(e));
    }
  }

  async function triggerRun(wf: WorkflowDto, parameters?: Record<string, string>) {
    setError('');
    try {
      const res = await fetchJson<{ id: string }>(`/api/workflows/${wf.id}/runs`, {
        method: 'POST',
        body: JSON.stringify({ triggeredBy: 'ui', parameters: parameters ?? null }),
      });
      setMessage(`Triggered run ${res.id}`);
      setRunModalWf(null);
    } catch (e) {
      setError(String(e));
    }
  }

  function openRunOrTrigger(wf: WorkflowDto) {
    const wfVars = safeParseJson<EditableVariable[]>(wf.variablesJson, []);
    if (wfVars.length > 0) {
      const defaults: Record<string, string> = {};
      wfVars.forEach((v) => { defaults[v.name] = v.defaultValue ?? ''; });
      setRunParams(defaults);
      setRunModalWf(wf);
    } else {
      void triggerRun(wf);
    }
  }

  async function archiveOrRestore(wf: WorkflowDto) {
    setError('');
    try {
      if (wf.isArchived) {
        await fetchJson(`/api/workflows/${wf.id}/restore`, { method: 'POST' });
        setMessage(`Restored ${wf.key} v${wf.version}`);
      } else {
        await fetchJson(`/api/workflows/${wf.id}`, { method: 'DELETE' });
        setMessage(`Archived ${wf.key} v${wf.version}`);
      }
      await loadAll();
    } catch (e) {
      setError(String(e));
    }
  }

  async function rollbackVersion(versionId: string) {
    setError('');
    try {
      await fetchJson(`/api/workflows/${versionId}/rollback`, { method: 'POST' });
      setMessage('Rolled back active workflow version.');
      await loadAll();
    } catch (e) {
      setError(String(e));
    }
  }

  async function exportBundle() {
    setError('');
    try {
      const bundle = await fetchJson<unknown>('/api/workflows/export');
      const blob = new Blob([JSON.stringify(bundle, null, 2)], { type: 'application/json' });
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = 'workflows-export.json';
      a.click();
      URL.revokeObjectURL(url);
    } catch (e) {
      setError(String(e));
    }
  }

  async function importBundleFile(file: File) {
    setError('');
    try {
      const text = await file.text();
      const res = await fetchJson<{ created: string[]; updated: string[]; errors: string[] }>('/api/workflows/import', {
        method: 'POST',
        body: text,
      });
      setMessage(`Imported: ${res.created.length} created, ${res.updated.length} updated, ${res.errors.length} error(s).`);
      if (res.errors.length > 0) setError(res.errors.join(' | '));
      await loadAll();
    } catch (e) {
      setError(String(e));
    }
  }

  async function toggleHold(wf: WorkflowDto) {
    setError('');
    try {
      const endpoint = wf.isHeld ? `/api/workflows/${wf.id}/release` : `/api/workflows/${wf.id}/hold`;
      await fetchJson(endpoint, { method: 'POST' });
      const refreshed = await fetchJson<WorkflowDto[]>('/api/workflows');
      setWorkflows(refreshed);
      const updated = refreshed.find((w) => w.id === wf.id) ?? null;
      setSelected(updated);
      setMessage(wf.isHeld ? `Released ${wf.key}` : `Held ${wf.key}`);
    } catch (e) {
      setError(String(e));
    }
  }

  async function previewVarFormula(idx: number, expr: string) {
    try {
      const res = await fetchJson<{ type: string; value: string }>('/api/formulas/preview', {
        method: 'POST',
        body: JSON.stringify({ expression: expr }),
      });
      setFormulaPreview((prev) => ({ ...prev, [idx]: `${res.value} (${res.type})` }));
    } catch (e) {
      setFormulaPreview((prev) => ({ ...prev, [idx]: `Error: ${String(e)}` }));
    }
  }

  function addStep() {
    const num = steps.length + 1;
    const key = `step_${num}`;
    const newStep: EditableStep = {
      id: `temp-${Date.now()}`,
      stepKey: key,
      name: `Step ${num}`,
      stepType: 'echo',
      joinCondition: 'all_succeeded',
      onFailure: 'abort',
      timeoutSeconds: 300,
      isSoftDisabled: false,
      priority: 50,
      retryPolicyJson: '{}',
      positionX: 120 + (steps.length % 4) * 200,
      positionY: 120 + Math.floor(steps.length / 4) * 120,
      inputsJson: '{}',
      targetSelectorJson: '{"mode":"co-located"}',
    };
    setSteps([...steps, newStep]);
    setActiveStepKey(key);
  }

  function removeStep(stepKey: string) {
    setSteps(steps.filter((s) => s.stepKey !== stepKey));
    setEdges(edges.filter((e) => e.stepKey !== stepKey && e.dependsOnStepKey !== stepKey));
    if (activeStepKey === stepKey) setActiveStepKey('');
  }

  function updateActiveStep(patch: Partial<EditableStep>) {
    setSteps((prev) => prev.map((s) => (s.stepKey === activeStepKey ? { ...s, ...patch } : s)));
  }

  async function addSchedule() {
    if (!selected || !schedName) return;
    try {
      await fetchJson(`/api/workflows/${selected.id}/schedules`, {
        method: 'POST',
        body: JSON.stringify({ name: schedName, triggerType: schedType, configJson: schedConfig, overlapPolicy }),
      });
      setSchedName('');
      setMessage('Schedule created.');
    } catch (e) {
      setError(String(e));
    }
  }

  const activeStep = steps.find((s) => s.stepKey === activeStepKey) ?? null;
  const activeSelector = safeParseJson<{ mode?: string; agent_id?: string; queue_name?: string; environment_id?: string }>(
    activeStep?.targetSelectorJson,
    { mode: 'co-located' },
  );
  const activeInputsObj = safeParseJson<Record<string, unknown>>(activeStep?.inputsJson, {});
  const isCodeStep = activeStep && ['python', 'bash', 'powershell', 'csharp'].includes(activeStep.stepType.toLowerCase());

  return (
    <div>
      <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
        <h2 style={{ margin: 0 }}>Workflows &amp; DAG Designer</h2>
        {canEdit && (
          <div className="row">
            <button onClick={startNewWorkflow}>+ New Workflow</button>
            <button className="secondary" onClick={() => void exportBundle()}>Export JSON</button>
            <label className="secondary" style={{ cursor: 'pointer', padding: '0.45rem 0.75rem', borderRadius: 6, border: '1px solid #cbd5e1', fontSize: '0.875rem', background: '#f8fafc' }}>
              Import JSON
              <input
                type="file"
                accept="application/json"
                style={{ display: 'none' }}
                onChange={(e) => {
                  const file = e.target.files?.[0];
                  if (file) void importBundleFile(file);
                  e.target.value = '';
                }}
              />
            </label>
            {selected && !editing && (
              <button className="secondary" onClick={() => startEditWorkflow(selected)}>Edit Selected</button>
            )}
          </div>
        )}
      </div>

      {error && <div className="error-text" style={{ marginBottom: '0.75rem' }}>{error}</div>}
      {message && <div className="success-text" style={{ marginBottom: '0.75rem' }}>{message}</div>}

      <div className="card">
        <div className="row" style={{ marginBottom: '0.75rem' }}>
          <input placeholder="Filter by folder (e.g. /finance)" value={folderFilter} onChange={(e) => setFolderFilter(e.target.value)} />
          <input placeholder="Filter by tag" value={tagFilter} onChange={(e) => setTagFilter(e.target.value)} />
          <label style={{ fontSize: '0.85rem', display: 'flex', alignItems: 'center', gap: '0.3rem' }}>
            <input type="checkbox" checked={showArchived} onChange={(e) => setShowArchived(e.target.checked)} />
            Show Archived
          </label>
        </div>
        <table>
          <thead><tr><th>Key</th><th>Folder</th><th>Name</th><th>Version</th><th>Steps</th><th>Actions</th></tr></thead>
          <tbody>
            {workflows.map((w) => (
              <tr
                key={w.id}
                onClick={() => { setSelected(w); setEditing(false); }}
                style={{ cursor: 'pointer', background: selected?.id === w.id ? '#eff6ff' : undefined, opacity: w.isArchived ? 0.6 : 1 }}
              >
                <td><strong>{w.key}</strong>{w.isHeld ? ' [HELD]' : ''}{w.isArchived ? ' [ARCHIVED]' : ''}</td>
                <td><code>{w.folderPath ?? '/'}</code></td>
                <td>{w.name}</td>
                <td>v{w.version}{w.isActive ? '' : ' (old)'}</td>
                <td>{w.steps.length}</td>
                <td>
                  <div className="row">
                    {canEdit && <button className="secondary" onClick={(e) => { e.stopPropagation(); startEditWorkflow(w); }}>Edit</button>}
                    {canEdit && <button className="secondary" onClick={(e) => { e.stopPropagation(); void toggleHold(w); }}>{w.isHeld ? 'Release' : 'Hold'}</button>}
                    {canEdit && <button className="secondary" onClick={(e) => { e.stopPropagation(); void archiveOrRestore(w); }}>{w.isArchived ? 'Restore' : 'Archive'}</button>}
                    {canEdit && !w.isArchived && <button onClick={(e) => { e.stopPropagation(); openRunOrTrigger(w); }}>Run Now</button>}
                  </div>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      {runModalWf && (
        <div className="card" style={{ border: '2px solid #2563eb' }}>
          <h3 style={{ marginTop: 0 }}>Run Workflow: {runModalWf.name}</h3>
          {safeParseJson<EditableVariable[]>(runModalWf.variablesJson, []).map((v) => (
            <div key={v.name} className="row" style={{ marginBottom: '0.5rem' }}>
              <label style={{ width: 180, fontSize: '0.85rem' }}>
                <strong>{v.name}</strong>{v.required ? ' *' : ''}
              </label>
              {v.allowedValues && v.allowedValues.length > 0 ? (
                <select
                  value={runParams[v.name] ?? ''}
                  onChange={(e) => setRunParams({ ...runParams, [v.name]: e.target.value })}
                >
                  {v.allowedValues.map((opt) => <option key={opt} value={opt}>{opt}</option>)}
                </select>
              ) : (
                <input
                  style={{ flex: 1 }}
                  placeholder={v.description ?? v.defaultValue ?? v.type}
                  value={runParams[v.name] ?? ''}
                  onChange={(e) => setRunParams({ ...runParams, [v.name]: e.target.value })}
                />
              )}
            </div>
          ))}
          <div className="row" style={{ marginTop: '0.75rem' }}>
            <button onClick={() => void triggerRun(runModalWf, runParams)}>Trigger Run</button>
            <button className="secondary" onClick={() => setRunModalWf(null)}>Cancel</button>
          </div>
        </div>
      )}

      {editing ? (
        <div className="card">
          <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
            <h3 style={{ margin: 0 }}>{isNew ? 'Create New Workflow' : `Edit Workflow: ${wfName}`}</h3>
            <div className="row">
              <button className="secondary" onClick={() => setEditing(false)}>Cancel</button>
              {!isNew && <button className="secondary" onClick={() => void saveWorkflow(true)}>Save as New Version</button>}
              <button onClick={() => void saveWorkflow(false)}>Save Workflow</button>
            </div>
          </div>

          <div className="row" style={{ marginBottom: '0.5rem' }}>
            <input placeholder="Key" value={wfKey} disabled={!isNew} onChange={(e) => setWfKey(e.target.value)} />
            <input placeholder="Name" style={{ flex: 1 }} value={wfName} onChange={(e) => setWfName(e.target.value)} />
            <input placeholder="Description" style={{ flex: 2 }} value={wfDesc} onChange={(e) => setWfDesc(e.target.value)} />
          </div>
          <div className="row" style={{ marginBottom: '1rem' }}>
            <input placeholder="Folder Path (e.g. /finance)" style={{ width: 210 }} value={wfFolder} onChange={(e) => setWfFolder(e.target.value)} />
            <input placeholder="Tags (comma-separated)" style={{ flex: 1 }} value={wfTags} onChange={(e) => setWfTags(e.target.value)} />
            <input placeholder="SLA Max Min (optional)" type="number" style={{ width: 170 }} value={slaMaxDuration} onChange={(e) => setSlaMaxDuration(e.target.value)} />
            <input placeholder="SLA Deadline HH:mm (optional)" style={{ width: 210 }} value={slaDeadlineTime} onChange={(e) => setSlaDeadlineTime(e.target.value)} />
            <input placeholder="SLA Warn %" type="number" style={{ width: 120 }} value={slaWarningPct} onChange={(e) => setSlaWarningPct(Number(e.target.value) || 80)} />
          </div>

          <DagCanvas
            nodes={steps.map((s) => ({
              id: s.stepKey,
              stepKey: s.stepKey,
              label: s.name,
              stepType: s.stepType,
              x: s.positionX,
              y: s.positionY,
            }))}
            edges={edges.map((e) => ({ fromId: e.dependsOnStepKey, toId: e.stepKey, condition: e.condition }))}
            selectedId={activeStepKey}
            onSelectNode={(n) => setActiveStepKey(n.stepKey)}
          />

          <div style={{ marginTop: '1.25rem' }}>
            <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.5rem' }}>
              <h4 style={{ margin: 0 }}>Variables &amp; Formulas</h4>
              <button className="secondary" onClick={() => setVars([...vars, { name: `var_${vars.length + 1}`, type: 'String', defaultValue: '', formula: '' }])}>+ Add Variable</button>
            </div>
            <table>
              <thead><tr><th>Name</th><th>Type</th><th>Default Value</th><th>Formula</th><th>Preview / Action</th></tr></thead>
              <tbody>
                {vars.map((v, idx) => (
                  <tr key={idx}>
                    <td><input value={v.name} onChange={(e) => setVars(vars.map((x, i) => (i === idx ? { ...x, name: e.target.value } : x)))} /></td>
                    <td>
                      <select value={v.type} onChange={(e) => setVars(vars.map((x, i) => (i === idx ? { ...x, type: e.target.value } : x)))}>
                        <option value="String">String</option>
                        <option value="Integer">Integer</option>
                        <option value="Date">Date</option>
                        <option value="DateTime">DateTime</option>
                      </select>
                    </td>
                    <td><input value={v.defaultValue ?? ''} onChange={(e) => setVars(vars.map((x, i) => (i === idx ? { ...x, defaultValue: e.target.value } : x)))} /></td>
                    <td><input style={{ width: '100%' }} placeholder="e.g. biz_prev('US_BANK')" value={v.formula ?? ''} onChange={(e) => setVars(vars.map((x, i) => (i === idx ? { ...x, formula: e.target.value } : x)))} /></td>
                    <td>
                      <div className="row">
                        {v.formula && <button className="secondary" onClick={() => void previewVarFormula(idx, v.formula!)}>Test</button>}
                        <button className="danger" onClick={() => setVars(vars.filter((_, i) => i !== idx))}>Remove</button>
                      </div>
                      {formulaPreview[idx] && <div style={{ fontSize: '0.75rem', marginTop: '0.2rem' }}>{formulaPreview[idx]}</div>}
                    </td>
                  </tr>
                ))}
                {vars.length === 0 && <tr><td colSpan={5}>No variables defined.</td></tr>}
              </tbody>
            </table>
          </div>

          <div className="grid-2" style={{ marginTop: '1.25rem' }}>
            <div>
              <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.5rem' }}>
                <h4 style={{ margin: 0 }}>Steps</h4>
                <button className="secondary" onClick={addStep}>+ Add Step</button>
              </div>
              <table>
                <thead><tr><th>Key</th><th>Type</th><th>Join</th><th></th></tr></thead>
                <tbody>
                  {steps.map((s) => (
                    <tr
                      key={s.stepKey}
                      onClick={() => setActiveStepKey(s.stepKey)}
                      style={{ cursor: 'pointer', background: activeStepKey === s.stepKey ? '#eff6ff' : undefined }}
                    >
                      <td><strong>{s.stepKey}</strong></td>
                      <td>{s.stepType}</td>
                      <td>{s.joinCondition}</td>
                      <td><button className="danger" onClick={(e) => { e.stopPropagation(); removeStep(s.stepKey); }}>X</button></td>
                    </tr>
                  ))}
                </tbody>
              </table>

              <h4 style={{ marginTop: '1rem' }}>Dependencies (DAG Edges)</h4>
              <div className="row" style={{ marginBottom: '0.5rem' }}>
                <select value={newEdgeFrom} onChange={(e) => setNewEdgeFrom(e.target.value)}>
                  <option value="">From Step...</option>
                  {steps.map((s) => <option key={s.stepKey} value={s.stepKey}>{s.stepKey}</option>)}
                </select>
                <span>&rarr;</span>
                <select value={newEdgeTo} onChange={(e) => setNewEdgeTo(e.target.value)}>
                  <option value="">To Step...</option>
                  {steps.map((s) => <option key={s.stepKey} value={s.stepKey}>{s.stepKey}</option>)}
                </select>
                <select value={newEdgeCond} onChange={(e) => setNewEdgeCond(e.target.value)}>
                  <option value="on_success">on_success</option>
                  <option value="on_completed">on_completed</option>
                  <option value="on_failed">on_failed</option>
                </select>
                <button
                  className="secondary"
                  onClick={() => {
                    if (newEdgeFrom && newEdgeTo && newEdgeFrom !== newEdgeTo) {
                      setEdges([...edges, { dependsOnStepKey: newEdgeFrom, stepKey: newEdgeTo, condition: newEdgeCond }]);
                      setNewEdgeFrom('');
                      setNewEdgeTo('');
                    }
                  }}
                >
                  Add Edge
                </button>
              </div>
              {edges.map((e, i) => (
                <div key={i} className="row" style={{ marginBottom: '0.25rem', fontSize: '0.85rem' }}>
                  <span>{e.dependsOnStepKey} &rarr; {e.stepKey} ({e.condition})</span>
                  <button className="secondary" onClick={() => setEdges(edges.filter((_, idx) => idx !== i))}>Remove</button>
                </div>
              ))}
            </div>

            <div>
              {activeStep ? (
                <div>
                  <h4 style={{ marginTop: 0 }}>Edit Step: {activeStep.stepKey}</h4>
                  <div className="row" style={{ marginBottom: '0.5rem' }}>
                    <input
                      placeholder="Step Name"
                      value={activeStep.name}
                      onChange={(e) => updateActiveStep({ name: e.target.value })}
                    />
                    <select value={activeStep.stepType} onChange={(e) => updateActiveStep({ stepType: e.target.value })}>
                      {STEP_TYPES.map((t) => <option key={t} value={t}>{t}</option>)}
                    </select>
                    <select value={activeStep.joinCondition} onChange={(e) => updateActiveStep({ joinCondition: e.target.value })}>
                      <option value="all_succeeded">all_succeeded</option>
                      <option value="all_completed">all_completed</option>
                      <option value="any_succeeded">any_succeeded</option>
                    </select>
                  </div>
                  <div className="row" style={{ marginBottom: '0.5rem' }}>
                    <select value={activeStep.onFailure} onChange={(e) => updateActiveStep({ onFailure: e.target.value })}>
                      <option value="abort">abort</option>
                      <option value="continue_on_error">continue_on_error</option>
                      <option value="branch_on_fail">branch_on_fail</option>
                    </select>
                    <input
                      type="number"
                      style={{ width: 110 }}
                      value={activeStep.timeoutSeconds}
                      onChange={(e) => updateActiveStep({ timeoutSeconds: Number(e.target.value) || 60 })}
                    />
                    <input
                      type="number"
                      style={{ width: 80 }}
                      placeholder="X"
                      value={activeStep.positionX}
                      onChange={(e) => updateActiveStep({ positionX: Number(e.target.value) || 0 })}
                    />
                    <input
                      type="number"
                      style={{ width: 80 }}
                      placeholder="Y"
                      value={activeStep.positionY}
                      onChange={(e) => updateActiveStep({ positionY: Number(e.target.value) || 0 })}
                    />
                  </div>
                  <div className="row" style={{ marginBottom: '0.5rem' }}>
                    <label style={{ fontSize: '0.85rem', display: 'flex', alignItems: 'center', gap: '0.3rem' }}>
                      <input
                        type="checkbox"
                        checked={activeStep.isSoftDisabled}
                        onChange={(e) => updateActiveStep({ isSoftDisabled: e.target.checked })}
                      />
                      Soft Disabled
                    </label>
                    <input
                      type="number"
                      style={{ width: 95 }}
                      placeholder="Priority"
                      title="Priority (1-100)"
                      value={activeStep.priority}
                      onChange={(e) => updateActiveStep({ priority: Number(e.target.value) || 50 })}
                    />
                    <input
                      style={{ flex: 1 }}
                      placeholder='Retry JSON e.g. {"maxAttempts":3,"delaySeconds":10,"backoffMultiplier":2}'
                      value={activeStep.retryPolicyJson}
                      onChange={(e) => updateActiveStep({ retryPolicyJson: e.target.value })}
                    />
                  </div>
                  <div className="row" style={{ marginBottom: '0.5rem' }}>
                    <select
                      value={activeSelector.mode ?? 'co-located'}
                      onChange={(e) => updateActiveStep({ targetSelectorJson: JSON.stringify({ ...activeSelector, mode: e.target.value }) })}
                    >
                      <option value="co-located">Co-Located Agent</option>
                      <option value="agent">Specific Agent</option>
                      <option value="queue">Queue Name</option>
                    </select>
                    {activeSelector.mode === 'agent' && (
                      <select
                        value={activeSelector.agent_id ?? ''}
                        onChange={(e) => updateActiveStep({ targetSelectorJson: JSON.stringify({ ...activeSelector, agent_id: e.target.value }) })}
                      >
                        <option value="">Select Agent...</option>
                        {agents.map((a) => <option key={a.id} value={a.id}>{a.name} ({a.osPlatform})</option>)}
                      </select>
                    )}
                    {activeSelector.mode === 'queue' && (
                      <input
                        placeholder="queue_name"
                        value={activeSelector.queue_name ?? ''}
                        onChange={(e) => updateActiveStep({ targetSelectorJson: JSON.stringify({ ...activeSelector, queue_name: e.target.value }) })}
                      />
                    )}
                  </div>
                  <div style={{ marginBottom: '0.5rem' }}>
                    <label style={{ fontSize: '0.8rem', color: '#4b5563', display: 'block', marginBottom: '0.2rem' }}>
                      Provisioned Environment (Agent-Prefixed)
                    </label>
                    <select
                      style={{ width: '100%' }}
                      value={activeSelector.environment_id ?? ''}
                      onChange={(e) => updateActiveStep({ targetSelectorJson: JSON.stringify({ ...activeSelector, environment_id: e.target.value }) })}
                    >
                      <option value="">(None / System default)</option>
                      {environments.map((env) => (
                        <option key={env.id} value={env.id}>
                          {env.displayName} ({env.runtime})
                        </option>
                      ))}
                    </select>
                  </div>
                  {isCodeStep ? (
                    <CodeEditor
                      language={activeStep.stepType.toLowerCase() as CodeLanguage}
                      value={String(activeInputsObj.script ?? activeInputsObj.code ?? '')}
                      onChange={(val) => {
                        const key = activeStep.stepType.toLowerCase() === 'csharp' ? 'code' : 'script';
                        updateActiveStep({ inputsJson: JSON.stringify({ ...activeInputsObj, [key]: val }) });
                      }}
                      csharpTfm={String(activeInputsObj.targetFramework ?? 'net11.0')}
                      onChangeCsharpTfm={(tfm) => updateActiveStep({ inputsJson: JSON.stringify({ ...activeInputsObj, targetFramework: tfm }) })}
                    />
                  ) : (
                    <div>
                      <label style={{ fontSize: '0.8rem', color: '#4b5563' }}>Step Inputs (JSON)</label>
                      <textarea
                        rows={7}
                        className="code-box"
                        style={{ width: '100%' }}
                        value={activeStep.inputsJson}
                        onChange={(e) => updateActiveStep({ inputsJson: e.target.value })}
                      />
                    </div>
                  )}
                </div>
              ) : (
                <p>Click a step node or row to edit it.</p>
              )}
            </div>
          </div>
        </div>
      ) : (
        selected && (
          <div className="card">
            <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
              <h3 style={{ margin: 0 }}>{selected.name} (v{selected.version})</h3>
              <div className="row">
                {canEdit && versions.length > 1 && (
                  <select
                    defaultValue=""
                    onChange={(e) => { if (e.target.value) void rollbackVersion(e.target.value); e.target.value = ''; }}
                  >
                    <option value="">Rollback to version...</option>
                    {versions.filter((v) => v.id !== selected.id).map((v) => (
                      <option key={v.id} value={v.id}>v{v.version} ({new Date(v.updatedAtUtc).toLocaleDateString()})</option>
                    ))}
                  </select>
                )}
                {canEdit && <button className="secondary" onClick={() => startEditWorkflow(selected)}>Edit Workflow &amp; Variables</button>}
              </div>
            </div>
            <DagCanvas
              nodes={selected.steps.map((s) => ({
                id: s.id,
                stepKey: s.stepKey,
                label: s.name,
                stepType: s.stepType,
                x: s.positionX,
                y: s.positionY,
              }))}
              edges={selected.dependencies.map((d) => ({
                fromId: d.dependsOnStepId,
                toId: d.stepId,
                condition: d.condition,
              }))}
            />
            {canEdit && (
              <div style={{ marginTop: '1rem' }}>
                <h4>Add Schedule / Trigger</h4>
                <div className="row" style={{ marginBottom: '0.5rem' }}>
                  <input placeholder="Schedule name" value={schedName} onChange={(e) => setSchedName(e.target.value)} />
                  <select value={schedType} onChange={(e) => setSchedType(e.target.value)}>
                    <option value="Cron">Cron / Date-Time</option>
                    <option value="BusinessCalendar">Business Calendar</option>
                    <option value="FileWatcher">File Watcher</option>
                    <option value="NatsQueue">NATS Queue</option>
                  </select>
                  <select value={overlapPolicy} onChange={(e) => setOverlapPolicy(e.target.value)}>
                    <option value="allow">allow</option>
                    <option value="skip">skip</option>
                    <option value="queue_one">queue_one</option>
                    <option value="cancel_previous">cancel_previous</option>
                  </select>
                </div>
                <textarea rows={2} style={{ width: '100%', marginBottom: '0.5rem' }} value={schedConfig} onChange={(e) => setSchedConfig(e.target.value)} />
                <button onClick={() => void addSchedule()}>Save Schedule</button>
              </div>
            )}
          </div>
        )
      )}
    </div>
  );
}
