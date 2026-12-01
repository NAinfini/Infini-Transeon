import { useEffect, useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { Provider, ReasoningEffort } from '../bridge/protocol';
import { useT } from '../i18n';
import { ServiceKey } from '../flow/ServiceKey';
import { ErrorNotice, Field, Modal, Spinner } from '../ui';

export function ServicesSection() {
  const t = useT();
  const [providers, setProviders] = useState<Provider[] | null>(null);
  const [open, setOpen] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<Provider | null>(null);

  const load = () =>
    call('providers.list', {})
      .then(setProviders)
      .catch((e) => {
        setError(errorCode(e));
        setProviders([]);
      });
  useEffect(() => {
    void load();
  }, []);

  if (providers === null) return <Spinner />;
  const replace = (next: Provider) => setProviders(providers.map((p) => (p.id === next.id ? next : p)));
  const importAdapter = async () => {
    setError(null);
    setNotice(null);
    try {
      const { provider } = await call('providers.importAdapter', {});
      if (provider) {
        setProviders([...providers, provider]);
        setNotice(t('services.imported', { name: provider.name }));
      }
    } catch (e) {
      setError(errorCode(e));
    }
  };
  const remove = async (provider: Provider) => {
    setRemoving(null);
    setError(null);
    try {
      await call('providers.remove', { providerId: provider.id });
      setProviders(providers.filter((p) => p.id !== provider.id));
    } catch (e) {
      setError(errorCode(e));
    }
  };

  return (
    <section className="card adv-section">
      <div className="row-actions">
        <button className="btn btn-small" onClick={() => setAdding(true)}>
          {t('services.add')}
        </button>
        <button className="btn btn-small btn-quiet" onClick={importAdapter}>
          {t('services.importAdapter')}
        </button>
      </div>
      {notice && (
        <div className="notice ok" role="status">
          {notice}
        </div>
      )}
      <ErrorNotice code={error} />
      <ul className="list">
        {providers.map((p) => (
          <li key={p.id} style={{ flexWrap: 'wrap' }}>
            <div className="grow">
              <div style={{ fontWeight: 600 }}>{p.name}</div>
              <div className="row-actions" style={{ marginTop: 4 }}>
                <span className="pill no-dot">{t(`services.${p.kind}`)}</span>
                {p.vision && <span className="pill no-dot accent">{t('services.vision')}</span>}
                {p.model && <span className="subtle">{p.model}</span>}
              </div>
            </div>
            <span className={`pill ${p.ready ? 'ok' : p.selectable ? 'warn' : ''}`}>
              {p.ready ? t('services.ready') : p.selectable ? t('services.needsKey') : t('services.unavailable')}
            </span>
            {p.selectable && (
              <button className="btn btn-small" aria-expanded={open === p.id} onClick={() => setOpen(open === p.id ? null : p.id)}>
                {open === p.id ? t('close') : t('edit')}
              </button>
            )}
            {open === p.id && (
              <div style={{ flexBasis: '100%', display: 'grid', gap: 16 }}>
                <ServiceKey provider={p} sourceLanguage="en" targetLanguage="zh-Hans" onProvider={replace} />
                {(p.canOverrideEndpoint || p.canOverrideModel || p.canOverrideReasoningEffort || p.requiresEndpoint) && (
                  <ProviderConnection key={`${p.endpoint}|${p.model}|${p.reasoningEffort}`} provider={p} onProvider={replace} />
                )}
                {p.kind === 'custom' && (
                  <div>
                    <button className="btn btn-small btn-quiet btn-danger" onClick={() => setRemoving(p)}>
                      {t('services.remove')}
                    </button>
                  </div>
                )}
              </div>
            )}
          </li>
        ))}
      </ul>

      {adding && (
        <AddCustomService
          onClose={() => setAdding(false)}
          onAdded={(p) => {
            setAdding(false);
            setProviders([...providers, p]);
            setOpen(p.id);
          }}
        />
      )}
      <Modal
        open={removing !== null}
        title={t('services.removeTitle', { name: removing?.name ?? '' })}
        onClose={() => setRemoving(null)}
        actions={
          <>
            <button className="btn" autoFocus onClick={() => setRemoving(null)}>
              {t('cancel')}
            </button>
            <button className="btn btn-primary" onClick={() => removing && remove(removing)}>
              {t('services.remove')}
            </button>
          </>
        }
      >
        <p className="muted">{t('services.removeBody')}</p>
      </Modal>
    </section>
  );
}

function ReasoningSelect(props: { id: string; value: ReasoningEffort | null; onChange: (value: ReasoningEffort | null) => void }) {
  const t = useT();
  return (
    <select
      id={props.id}
      className="select"
      value={props.value ?? ''}
      onChange={(e) => props.onChange((e.target.value || null) as ReasoningEffort | null)}
    >
      <option value="">{t('services.reasoning.default')}</option>
      {(['low', 'medium', 'high'] as const).map((v) => (
        <option key={v} value={v}>
          {t(`services.reasoning.${v}`)}
        </option>
      ))}
    </select>
  );
}

const hostOf = (url: string | null) => {
  try {
    return url ? new URL(url).host : null;
  } catch {
    return null;
  }
};

/** Endpoint, model and reasoning overrides; an empty field means the provider's default. */
function ProviderConnection({ provider, onProvider }: { provider: Provider; onProvider: (p: Provider) => void }) {
  const t = useT();
  const overridden = (value: string | null, fallback: string | null) => (value && value !== fallback ? value : '');
  const [endpoint, setEndpoint] = useState(overridden(provider.endpoint, provider.defaultEndpoint));
  const [model, setModel] = useState(overridden(provider.model, provider.defaultModel));
  const [effort, setEffort] = useState<ReasoningEffort | null>(provider.reasoningEffort);
  const [apiKey, setApiKey] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);

  const nextHost = hostOf(endpoint.trim() || provider.defaultEndpoint);
  const needsKey =
    provider.credentials.some((c) => c.present) && nextHost !== null && nextHost !== hostOf(provider.endpoint);

  const save = async (values: { endpoint: string; model: string; effort: ReasoningEffort | null }) => {
    setBusy(true);
    setError(null);
    setSaved(false);
    try {
      const next = await call('providers.configure', {
        providerId: provider.id,
        endpoint: values.endpoint.trim() || null,
        model: values.model.trim() || null,
        reasoningEffort: values.effort,
        apiKey: apiKey.trim() || null,
      });
      setApiKey('');
      onProvider(next);
      setSaved(true);
    } catch (e) {
      setError(errorCode(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <form
      className="toggle-card"
      style={{ display: 'grid', gap: 12 }}
      aria-label={t('services.connection')}
      onSubmit={(e) => {
        e.preventDefault();
        void save({ endpoint, model, effort });
      }}
    >
      <strong>{t('services.connection')}</strong>
      <div className="form-grid">
        {(provider.canOverrideEndpoint || provider.requiresEndpoint) && (
          <Field
            label={t('services.endpoint')}
            hint={provider.defaultEndpoint ? t('services.defaultValue', { value: provider.defaultEndpoint }) : t('services.endpointHint')}
          >
            {(id) => (
              <input
                id={id}
                className="input"
                inputMode="url"
                spellCheck={false}
                placeholder={provider.defaultEndpoint ?? 'https://'}
                value={endpoint}
                onChange={(e) => setEndpoint(e.target.value)}
              />
            )}
          </Field>
        )}
        {provider.canOverrideModel && (
          <Field label={t('services.model')} hint={provider.defaultModel ? t('services.defaultValue', { value: provider.defaultModel }) : undefined}>
            {(id) => (
              <input
                id={id}
                className="input"
                spellCheck={false}
                placeholder={provider.defaultModel ?? ''}
                value={model}
                onChange={(e) => setModel(e.target.value)}
              />
            )}
          </Field>
        )}
        {provider.canOverrideReasoningEffort && (
          <Field label={t('services.reasoning')}>{(id) => <ReasoningSelect id={id} value={effort} onChange={setEffort} />}</Field>
        )}
        {needsKey && (
          <Field label={t('services.newKey')} hint={t('services.newKeyHint')}>
            {(id) => (
              <input
                id={id}
                className="input"
                type="password"
                autoComplete="off"
                value={apiKey}
                onChange={(e) => setApiKey(e.target.value)}
              />
            )}
          </Field>
        )}
      </div>
      <ErrorNotice code={error} />
      <div className="row-actions" style={{ alignItems: 'center' }}>
        <button className="btn btn-primary btn-small" type="submit" disabled={busy || (needsKey && !apiKey.trim())}>
          {busy && <Spinner />}
          {t('save')}
        </button>
        <button
          className="btn btn-quiet btn-small"
          type="button"
          disabled={busy}
          onClick={() => {
            setEndpoint('');
            setModel('');
            setEffort(null);
            void save({ endpoint: '', model: '', effort: null });
          }}
        >
          {t('services.useDefaults')}
        </button>
        {saved && <span className="pill ok">{t('saved')}</span>}
      </div>
    </form>
  );
}

function AddCustomService(props: { onClose: () => void; onAdded: (provider: Provider) => void }) {
  const t = useT();
  const [form, setForm] = useState({ name: '', endpoint: '', model: '', apiKey: '' });
  const [effort, setEffort] = useState<ReasoningEffort | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const complete = form.name.trim() && form.endpoint.trim() && form.model.trim() && form.apiKey.trim();
  const add = async () => {
    setBusy(true);
    setError(null);
    try {
      props.onAdded(await call('providers.addCustom', { ...form, reasoningEffort: effort }));
    } catch (e) {
      setError(errorCode(e));
    } finally {
      setBusy(false);
    }
  };
  const text = (key: 'name' | 'endpoint' | 'model', label: string, placeholder?: string, hint?: string) => (
    <Field label={label} hint={hint}>
      {(id) => (
        <input
          id={id}
          className="input"
          spellCheck={false}
          autoFocus={key === 'name'}
          placeholder={placeholder}
          value={form[key]}
          onChange={(e) => setForm({ ...form, [key]: e.target.value })}
        />
      )}
    </Field>
  );
  return (
    <Modal
      open
      title={t('services.addTitle')}
      onClose={props.onClose}
      testId="add-service"
      actions={
        <>
          <button className="btn" onClick={props.onClose}>
            {t('cancel')}
          </button>
          <button className="btn btn-primary" disabled={!complete || busy} onClick={add}>
            {busy && <Spinner />}
            {t('add')}
          </button>
        </>
      }
    >
      <p className="muted">{t('services.addHint')}</p>
      {text('name', t('services.name'), 'My LLM')}
      {text('endpoint', t('services.endpoint'), 'https://api.example.com/v1', t('services.endpointHint'))}
      {text('model', t('services.model'), 'gpt-4o-mini')}
      <Field label={t('services.reasoning')}>{(id) => <ReasoningSelect id={id} value={effort} onChange={setEffort} />}</Field>
      <Field label={t('step3.apiKey')}>
        {(id) => (
          <input
            id={id}
            className="input"
            type="password"
            autoComplete="off"
            value={form.apiKey}
            onChange={(e) => setForm({ ...form, apiKey: e.target.value })}
          />
        )}
      </Field>
      <ErrorNotice code={error} />
    </Modal>
  );
}
