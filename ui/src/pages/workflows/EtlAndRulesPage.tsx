import { useState } from 'react';
import { fetchJson, type FormatGuessDto } from '../../api/client';

export function EtlAndRulesPage() {
  const [sampleText, setSampleText] = useState('id,name,amount\n1,Alice,120.5\n2,Bob,99.0');
  const [llmEndpoint, setLlmEndpoint] = useState('');
  const [guess, setGuess] = useState<FormatGuessDto | null>(null);
  const [rulesJson, setRulesJson] = useState('[{"WorkflowName":"Filter","Rules":[{"RuleName":"HighAmount","Expression":"input1.amount > 100"}]}]');
  const [ruleValidation, setRuleValidation] = useState<{ isValid: boolean; error?: string } | null>(null);

  async function guessFormat() {
    const res = await fetchJson<FormatGuessDto>('/api/etl/guess-format', {
      method: 'POST',
      body: JSON.stringify({ sampleText, localLlmEndpoint: llmEndpoint || null }),
    });
    setGuess(res);
  }

  async function validateRules() {
    const res = await fetchJson<{ isValid: boolean; error?: string }>('/api/rulesets/validate', {
      method: 'POST',
      body: JSON.stringify({ rulesJson }),
    });
    setRuleValidation(res);
  }

  return (
    <div className="grid-2">
      <div className="card">
        <h2>ETL Format Guesser</h2>
        <input style={{ width: '100%', marginBottom: '0.5rem' }} placeholder="Optional local LLM endpoint (OpenAI-compatible)" value={llmEndpoint} onChange={(e) => setLlmEndpoint(e.target.value)} />
        <textarea rows={6} style={{ width: '100%', marginBottom: '0.5rem' }} value={sampleText} onChange={(e) => setSampleText(e.target.value)} />
        <button onClick={() => void guessFormat()}>Infer Format</button>
        {guess && (
          <pre className="code-box" style={{ marginTop: '0.75rem' }}>{JSON.stringify(guess, null, 2)}</pre>
        )}
      </div>

      <div className="card">
        <h2>Declarative Rules Engine</h2>
        <textarea rows={8} className="code-box" style={{ width: '100%', marginBottom: '0.5rem' }} value={rulesJson} onChange={(e) => setRulesJson(e.target.value)} />
        <button onClick={() => void validateRules()}>Validate Rules</button>
        {ruleValidation && (
          <div className={ruleValidation.isValid ? 'success-text' : 'error-text'} style={{ marginTop: '0.5rem' }}>
            {ruleValidation.isValid ? 'Rules JSON is valid.' : `Invalid: ${ruleValidation.error}`}
          </div>
        )}
      </div>
    </div>
  );
}
