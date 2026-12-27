import { useEffect, useState } from 'react';
import { fetchJson, type CalendarDto, type HolidayDto } from '../../api/client';
import { useAuth } from '../../auth/AuthContext';

export function CalendarsPage() {
  const { hasRole } = useAuth();
  const isAdmin = hasRole('Admin');

  const [calendars, setCalendars] = useState<CalendarDto[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);

  // Create calendar form
  const [code, setCode] = useState('');
  const [name, setName] = useState('');
  const [tz, setTz] = useState('UTC');

  // Edit calendar form
  const [editName, setEditName] = useState('');
  const [editDesc, setEditDesc] = useState('');
  const [editTz, setEditTz] = useState('UTC');

  // Holidays management
  const [holidayFilter, setHolidayFilter] = useState('');
  const [newHolidayDate, setNewHolidayDate] = useState('');
  const [newHolidayName, setNewHolidayName] = useState('');
  const [editingHolidayId, setEditingHolidayId] = useState<string | null>(null);
  const [editHolidayDate, setEditHolidayDate] = useState('');
  const [editHolidayName, setEditHolidayName] = useState('');

  const [message, setMessage] = useState('');

  async function load(selectId?: string | null) {
    const data = await fetchJson<CalendarDto[]>('/api/calendars');
    setCalendars(data);
    const targetId = selectId !== undefined ? selectId : selectedId;
    if (targetId) {
      const found = data.find((c) => c.id === targetId);
      if (found) {
        setEditName(found.name);
        setEditDesc(found.description);
        setEditTz(found.timeZoneId);
      } else {
        setSelectedId(null);
      }
    }
  }

  useEffect(() => {
    let active = true;
    void fetchJson<CalendarDto[]>('/api/calendars').then((data) => {
      if (active) setCalendars(data);
    });
    return () => { active = false; };
  }, []);

  function selectCalendar(cal: CalendarDto) {
    setSelectedId(cal.id);
    setEditName(cal.name);
    setEditDesc(cal.description);
    setEditTz(cal.timeZoneId);
    setEditingHolidayId(null);
    setMessage('');
  }

  async function createCalendar() {
    if (!code || !name) return;
    await fetchJson('/api/calendars', {
      method: 'POST',
      body: JSON.stringify({ code, name, timeZoneId: tz }),
    });
    setCode('');
    setName('');
    setMessage('Calendar created.');
    await load();
  }

  async function saveCalendar() {
    if (!selectedId) return;
    await fetchJson(`/api/calendars/${selectedId}`, {
      method: 'PUT',
      body: JSON.stringify({ name: editName, description: editDesc, timeZoneId: editTz }),
    });
    setMessage('Calendar updated.');
    await load(selectedId);
  }

  async function deleteCalendar(id: string) {
    await fetchJson(`/api/calendars/${id}`, { method: 'DELETE' });
    setSelectedId(null);
    setMessage('Calendar deleted.');
    await load(null);
  }

  async function addHoliday() {
    if (!selectedId || !newHolidayDate || !newHolidayName) return;
    await fetchJson(`/api/calendars/${selectedId}/holidays`, {
      method: 'POST',
      body: JSON.stringify({ holidayDate: newHolidayDate, name: newHolidayName }),
    });
    setNewHolidayDate('');
    setNewHolidayName('');
    setMessage('Holiday added.');
    await load(selectedId);
  }

  function startEditHoliday(h: HolidayDto) {
    setEditingHolidayId(h.id);
    setEditHolidayDate(h.holidayDate);
    setEditHolidayName(h.name);
  }

  async function saveHoliday(holidayId: string) {
    if (!selectedId) return;
    await fetchJson(`/api/calendars/${selectedId}/holidays/${holidayId}`, {
      method: 'PUT',
      body: JSON.stringify({ holidayDate: editHolidayDate, name: editHolidayName }),
    });
    setEditingHolidayId(null);
    setMessage('Holiday updated.');
    await load(selectedId);
  }

  async function deleteHoliday(holidayId: string) {
    if (!selectedId) return;
    await fetchJson(`/api/calendars/${selectedId}/holidays/${holidayId}`, { method: 'DELETE' });
    setMessage('Holiday deleted.');
    await load(selectedId);
  }

  const selected = calendars.find((c) => c.id === selectedId) ?? null;
  const visibleHolidays = (selected?.holidays ?? []).filter((h) => {
    if (!holidayFilter.trim()) return true;
    const q = holidayFilter.toLowerCase();
    return h.holidayDate.includes(q) || h.name.toLowerCase().includes(q);
  });

  return (
    <div>
      <h2>Business Calendars</h2>
      {message && <div className="success-text" style={{ marginBottom: '0.75rem' }}>{message}</div>}

      {isAdmin && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>Create Calendar</h3>
          <div className="row">
            <input placeholder="Code (e.g. EU_BANK)" value={code} onChange={(e) => setCode(e.target.value)} />
            <input placeholder="Name" value={name} onChange={(e) => setName(e.target.value)} />
            <input placeholder="TimeZone (e.g. Europe/Berlin)" value={tz} onChange={(e) => setTz(e.target.value)} />
            <button onClick={() => void createCalendar()}>Add Calendar</button>
          </div>
        </div>
      )}

      <div className="card">
        <table>
          <thead><tr><th>Code</th><th>Name</th><th>Time Zone</th><th>Holidays</th></tr></thead>
          <tbody>
            {calendars.map((c) => (
              <tr
                key={c.id}
                onClick={() => selectCalendar(c)}
                style={{ cursor: 'pointer', background: selectedId === c.id ? '#eff6ff' : undefined }}
              >
                <td><strong>{c.code}</strong></td>
                <td>{c.name}</td>
                <td>{c.timeZoneId}</td>
                <td>{c.holidayCount}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      {selected && (
        <div className="card">
          <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
            <h3 style={{ margin: 0 }}>{selected.code} — Calendar &amp; Holidays</h3>
            {isAdmin && (
              <button className="danger" onClick={() => void deleteCalendar(selected.id)}>Delete Calendar</button>
            )}
          </div>

          {isAdmin && (
            <div className="row" style={{ marginBottom: '1rem' }}>
              <input placeholder="Name" value={editName} onChange={(e) => setEditName(e.target.value)} />
              <input placeholder="Description" style={{ flex: 1 }} value={editDesc} onChange={(e) => setEditDesc(e.target.value)} />
              <input placeholder="Time Zone" value={editTz} onChange={(e) => setEditTz(e.target.value)} />
              <button onClick={() => void saveCalendar()}>Save Calendar</button>
            </div>
          )}

          <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.5rem' }}>
            <h4 style={{ margin: 0 }}>Holidays ({visibleHolidays.length})</h4>
            <input placeholder="Filter by year or name..." value={holidayFilter} onChange={(e) => setHolidayFilter(e.target.value)} />
          </div>

          {isAdmin && (
            <div className="row" style={{ marginBottom: '0.75rem' }}>
              <input type="date" value={newHolidayDate} onChange={(e) => setNewHolidayDate(e.target.value)} />
              <input placeholder="Holiday name" style={{ flex: 1 }} value={newHolidayName} onChange={(e) => setNewHolidayName(e.target.value)} />
              <button onClick={() => void addHoliday()}>Add Holiday</button>
            </div>
          )}

          <table>
            <thead><tr><th>Date</th><th>Name</th>{isAdmin && <th>Actions</th>}</tr></thead>
            <tbody>
              {visibleHolidays.map((h) => (
                <tr key={h.id}>
                  <td>
                    {editingHolidayId === h.id
                      ? <input type="date" value={editHolidayDate} onChange={(e) => setEditHolidayDate(e.target.value)} />
                      : h.holidayDate}
                  </td>
                  <td>
                    {editingHolidayId === h.id
                      ? <input value={editHolidayName} onChange={(e) => setEditHolidayName(e.target.value)} />
                      : h.name}
                  </td>
                  {isAdmin && (
                    <td>
                      <div className="row">
                        {editingHolidayId === h.id ? (
                          <>
                            <button onClick={() => void saveHoliday(h.id)}>Save</button>
                            <button className="secondary" onClick={() => setEditingHolidayId(null)}>Cancel</button>
                          </>
                        ) : (
                          <>
                            <button className="secondary" onClick={() => startEditHoliday(h)}>Edit</button>
                            <button className="danger" onClick={() => void deleteHoliday(h.id)}>Delete</button>
                          </>
                        )}
                      </div>
                    </td>
                  )}
                </tr>
              ))}
              {visibleHolidays.length === 0 && <tr><td colSpan={isAdmin ? 3 : 2}>No holidays match the filter.</td></tr>}
            </tbody>
          </table>
        </div>
      )}
    </div>
  );
}
