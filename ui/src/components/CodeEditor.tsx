export type CodeLanguage = 'python' | 'bash' | 'powershell' | 'csharp';

function validateSyntax(code: string, language: CodeLanguage): string | null {
  const stack: string[] = [];
  const pairs: Record<string, string> = { '(': ')', '[': ']', '{': '}' };
  const closers = new Set(Object.values(pairs));

  for (const ch of code) {
    if (pairs[ch]) {
      stack.push(pairs[ch]);
    } else if (closers.has(ch)) {
      if (stack.pop() !== ch) return `Unmatched '${ch}' detected.`;
    }
  }
  if (stack.length > 0) return `Unclosed delimiter; expected '${stack[stack.length - 1]}'.`;
  if (language === 'csharp' && /\bnet8\.0\b|\bnet9\.0\b/.test(code)) {
    return 'C# steps strictly allow only net10.0 or net11.0.';
  }
  return null;
}

export function CodeEditor({
  language,
  value,
  onChange,
  csharpTfm,
  onChangeCsharpTfm,
}: {
  language: CodeLanguage;
  value: string;
  onChange: (v: string) => void;
  csharpTfm?: string;
  onChangeCsharpTfm?: (tfm: string) => void;
}) {
  const validationError = validateSyntax(value, language);

  return (
    <div>
      <div className="row" style={{ marginBottom: '0.4rem', justifyContent: 'space-between' }}>
        <span style={{ fontSize: '0.8rem', fontWeight: 600, color: '#4b5563' }}>
          Editor ({language})
        </span>
        {language === 'csharp' && onChangeCsharpTfm && (
          <select value={csharpTfm ?? 'net11.0'} onChange={(e) => onChangeCsharpTfm(e.target.value)}>
            <option value="net10.0">net10.0</option>
            <option value="net11.0">net11.0</option>
          </select>
        )}
      </div>
      <textarea
        value={value}
        onChange={(e) => onChange(e.target.value)}
        rows={8}
        spellCheck={false}
        className="code-box"
        style={{ width: '100%', resize: 'vertical' }}
      />
      {validationError ? (
        <div className="error-text" style={{ marginTop: '0.3rem' }}>Validation warning: {validationError}</div>
      ) : (
        <div className="success-text" style={{ marginTop: '0.3rem' }}>Syntax check OK</div>
      )}
    </div>
  );
}
