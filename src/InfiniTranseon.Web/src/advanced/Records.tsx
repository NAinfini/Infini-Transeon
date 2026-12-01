import { useEffect, useState, type ReactNode } from 'react';
import { call, errorCode } from '../bridge/client';
import type { DiagnosticItem, GlossaryEntry, GlossaryView, HistoryItem } from '../bridge/protocol';
import { useT } from '../i18n';
import { ErrorNotice, Field, Modal, Spinner } from '../ui';
import { ProfilePicker } from './Profiles';
import { useProfiles } from './useProfiles';

const formatTime = (iso: string) => {
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString();
};

function WithProfile({ children }: { children: (profileId: string) => ReactNode }) {
  const t = useT();
  const { profiles, selected, setSelected, error } = useProfiles();
  if (profiles === null) return <Spinner />;
  if (profiles.length === 0)
    return (
      <div className="card adv-section">
        <ErrorNotice code={error} />
        <p className="muted">{t('adv.noProfiles')}</p>
      </div>
    );
  return (
    <>
      <ProfilePicker profiles={profiles} selected={selected} onSelect={setSelected} />
      {selected && children(selected)}
    </>
  );
}

export function HistorySection() {
  return <WithProfile>{(id) => <HistoryList key={id} profileId={id} />}</WithProfile>;
}

function HistoryList({ profileId }: { profileId: string }) {
  const t = useT();
  const [items, setItems] = useState<HistoryItem[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    call('history.list', { profileId })
      .then(setItems)
      .catch((e) => {
        setError(errorCode(e));
        setItems([]);
      });
  }, [profileId]);
  if (items === null) return <Spinner />;
  return (
    <section className="card adv-section">
      <ErrorNotice code={error} />
      {items.length === 0 ? (
        <p className="muted">{t('history.empty')}</p>
      ) : (
        <ul className="list">
          {items.map((item) => (
            <li key={item.id} style={{ alignItems: 'flex-start' }}>
              <div className="grow history-item">
                <span className="src">{item.sourceText}</span>
                {item.translations.map((tr, i) => (
                  <span key={i}>{tr.text}</span>
                ))}
              </div>
              <span className="subtle">
                {item.region} · {formatTime(item.time)}
              </span>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

export function GlossarySection() {
  return <WithProfile>{(id) => <Glossary key={id} profileId={id} />}</WithProfile>;
}

function Glossary({ profileId }: { profileId: string }) {
  const t = useT();
  const [view, setView] = useState<GlossaryView | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [editing, setEditing] = useState<{ entry: GlossaryEntry; replacing: string | null } | null>(null);
  const [accepting, setAccepting] = useState<{ source: string; target: string } | null>(null);
  const [exported, setExported] = useState(false);

  const run = async (action: () => Promise<GlossaryView>) => {
    setBusy(true);
    setError(null);
    try {
      setView(await action());
    } catch (e) {
      setError(errorCode(e));
    } finally {
      setBusy(false);
    }
  };
  useEffect(() => {
    void run(() => call('glossary.get', { profileId }));
  }, [profileId]);

  if (!view) return error ? <ErrorNotice code={error} /> : <Spinner />;
  const importFile = () =>
    run(async () => (await call('glossary.import', { profileId })) ?? view);
  const exportFile = async () => {
    setError(null);
    setExported(false);
    try {
      setExported((await call('glossary.export', { profileId })).saved);
    } catch (e) {
      setError(errorCode(e));
    }
  };
  return (
    <>
      <section className="card adv-section" aria-labelledby="suggestions-title">
        <div className="panel-head" style={{ marginBottom: 0 }}>
          <div>
            <h2 id="suggestions-title">{t('glossary.suggestions')}</h2>
            <p className="subtle" style={{ marginTop: 4 }}>
              {t('glossary.suggestHint')}
            </p>
          </div>
          <button className="btn" disabled={busy} onClick={() => run(() => call('glossary.suggest', { profileId }))}>
            {busy && <Spinner />}
            {t('glossary.findNames')}
          </button>
        </div>
        {view.suggestions.length === 0 ? (
          <p className="muted">{t('glossary.noSuggestions')}</p>
        ) : (
          <ul className="list">
            {view.suggestions.map((s) => (
              <li key={s.source}>
                <div className="grow">
                  <strong>{s.source}</strong>{' '}
                  <span className="subtle">
                    {s.kind} · {t('glossary.seen', { n: s.occurrences })}
                  </span>
                </div>
                <div className="row-actions">
                  <button className="btn btn-small btn-primary" onClick={() => setAccepting({ source: s.source, target: '' })}>
                    {t('glossary.accept')}
                  </button>
                  <button
                    className="btn btn-small btn-quiet"
                    onClick={() => run(() => call('glossary.reject', { profileId, source: s.source }))}
                  >
                    {t('glossary.reject')}
                  </button>
                </div>
              </li>
            ))}
          </ul>
        )}
      </section>

      <section className="card adv-section">
        <div className="row-actions" style={{ justifyContent: 'space-between', alignItems: 'center' }}>
          <h2>{t('adv.glossary')}</h2>
          <div className="row-actions" style={{ alignItems: 'center' }}>
            {exported && <span className="pill ok">{t('glossary.exported')}</span>}
            <button className="btn btn-small btn-quiet" disabled={busy} onClick={importFile}>
              {t('glossary.import')}
            </button>
            <button className="btn btn-small btn-quiet" onClick={exportFile}>
              {t('glossary.export')}
            </button>
            <button className="btn btn-small" onClick={() => setEditing({ entry: { source: '', target: '', notes: '' }, replacing: null })}>
              {t('glossary.add')}
            </button>
          </div>
        </div>
        {view.entries.length === 0 ? (
          <p className="muted">{t('glossary.empty')}</p>
        ) : (
          <table className="table">
            <thead>
              <tr>
                <th>{t('glossary.source')}</th>
                <th>{t('glossary.target')}</th>
                <th>{t('glossary.notes')}</th>
                <th>
                  <span className="visually-hidden">{t('edit')}</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {view.entries.map((entry) => (
                <tr key={entry.source}>
                  <td>{entry.source}</td>
                  <td>{entry.target}</td>
                  <td className="subtle">{entry.notes}</td>
                  <td style={{ textAlign: 'right', whiteSpace: 'nowrap' }}>
                    <button className="btn btn-small btn-quiet" onClick={() => setEditing({ entry, replacing: entry.source })}>
                      {t('edit')}
                    </button>
                    <button
                      className="btn btn-small btn-quiet btn-danger"
                      onClick={() => run(() => call('glossary.remove', { profileId, source: entry.source }))}
                    >
                      {t('delete')}
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </section>
      <StylePrompts view={view} busy={busy} onRun={run} profileId={profileId} />
      <ErrorNotice code={error} />

      <Modal
        open={editing !== null}
        title={editing?.replacing ? t('edit') : t('glossary.add')}
        onClose={() => setEditing(null)}
        actions={
          <>
            <button className="btn" onClick={() => setEditing(null)}>
              {t('cancel')}
            </button>
            <button
              className="btn btn-primary"
              disabled={!editing?.entry.source.trim() || !editing?.entry.target.trim()}
              onClick={() => {
                const current = editing!;
                setEditing(null);
                void run(() => call('glossary.upsert', { profileId, entry: current.entry, replacing: current.replacing }));
              }}
            >
              {t('save')}
            </button>
          </>
        }
      >
        {editing && (
          <>
            {(['source', 'target', 'notes'] as const).map((key) => (
              <Field key={key} label={t(`glossary.${key}`)}>
                {(id) => (
                  <input
                    id={id}
                    className="input"
                    autoFocus={key === 'source'}
                    value={editing.entry[key]}
                    onChange={(e) => setEditing({ ...editing, entry: { ...editing.entry, [key]: e.target.value } })}
                  />
                )}
              </Field>
            ))}
          </>
        )}
      </Modal>

      <Modal
        open={accepting !== null}
        title={t('glossary.acceptTitle', { source: accepting?.source ?? '' })}
        onClose={() => setAccepting(null)}
        actions={
          <>
            <button className="btn" onClick={() => setAccepting(null)}>
              {t('cancel')}
            </button>
            <button
              className="btn btn-primary"
              disabled={!accepting?.target.trim()}
              onClick={() => {
                const current = accepting!;
                setAccepting(null);
                void run(() => call('glossary.accept', { profileId, source: current.source, target: current.target.trim() }));
              }}
            >
              {t('add')}
            </button>
          </>
        }
      >
        {accepting && (
          <Field label={t('glossary.target')}>
            {(id) => (
              <input
                id={id}
                className="input"
                autoFocus
                value={accepting.target}
                onChange={(e) => setAccepting({ ...accepting, target: e.target.value })}
              />
            )}
          </Field>
        )}
      </Modal>
    </>
  );
}

/** Style prompt versions: pick the one in use, or save the edited text as a new version. */
function StylePrompts(props: {
  view: GlossaryView;
  busy: boolean;
  profileId: string;
  onRun: (action: () => Promise<GlossaryView>) => Promise<void>;
}) {
  const t = useT();
  const { view, profileId } = props;
  const active = view.stylePrompts.find((p) => p.version === view.activeStylePrompt) ?? null;
  const [name, setName] = useState('');
  const [template, setTemplate] = useState(active?.template ?? '');
  return (
    <section className="card adv-section" aria-labelledby="prompts-title">
      <div>
        <h2 id="prompts-title">{t('prompts.title')}</h2>
        <p className="subtle" style={{ marginTop: 4 }}>
          {t('prompts.hint')}
        </p>
      </div>
      {view.stylePrompts.length === 0 ? (
        <p className="muted">{t('prompts.none')}</p>
      ) : (
        <div style={{ maxWidth: 360 }}>
          <Field label={t('prompts.version')}>
            {(id) => (
              <select
                id={id}
                className="select"
                disabled={props.busy}
                value={view.activeStylePrompt}
                onChange={(e) => {
                  const version = Number(e.target.value);
                  setTemplate(view.stylePrompts.find((p) => p.version === version)?.template ?? '');
                  void props.onRun(() => call('glossary.activatePrompt', { profileId, version }));
                }}
              >
                {view.stylePrompts.map((p) => (
                  <option key={p.version} value={p.version}>
                    v{p.version} · {p.name} · {formatTime(p.createdAt)}
                  </option>
                ))}
              </select>
            )}
          </Field>
        </div>
      )}
      <Field label={t('prompts.template')}>
        {(id) => <textarea id={id} className="input" rows={5} value={template} onChange={(e) => setTemplate(e.target.value)} />}
      </Field>
      <div className="row-actions" style={{ alignItems: 'flex-end' }}>
        <div style={{ minWidth: 240 }}>
          <Field label={t('prompts.name')}>
            {(id) => <input id={id} className="input" value={name} onChange={(e) => setName(e.target.value)} />}
          </Field>
        </div>
        <button
          className="btn btn-primary btn-small"
          disabled={props.busy || !name.trim() || !template.trim()}
          onClick={async () => {
            await props.onRun(() => call('glossary.savePrompt', { profileId, name: name.trim(), template }));
            setName('');
          }}
        >
          {t('prompts.saveNew')}
        </button>
      </div>
      <p className="subtle">{t('prompts.cacheNote')}</p>
    </section>
  );
}

export function ActivitySection() {
  const t = useT();
  const [items, setItems] = useState<DiagnosticItem[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    call('diagnostics.list', {})
      .then(setItems)
      .catch((e) => {
        setError(errorCode(e));
        setItems([]);
      });
  }, []);
  if (items === null) return <Spinner />;
  return (
    <section className="card adv-section">
      <ErrorNotice code={error} />
      {items.length === 0 ? (
        <p className="muted">{t('activity.empty')}</p>
      ) : (
        <ul className="list">
          {items.map((item, i) => (
            <li key={i} style={{ alignItems: 'flex-start' }}>
              <span className={`pill ${item.severity === 'error' ? 'bad' : item.severity === 'warning' ? 'warn' : ''}`}>
                {item.severity}
              </span>
              <div className="grow">
                <div>{item.message}</div>
                <div className="subtle">
                  <code>{item.code}</code>
                </div>
              </div>
              <span className="subtle">{formatTime(item.time)}</span>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
