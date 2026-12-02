import { useEffect, useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { Provider, ProviderTestResult, ReasoningEffort } from '../bridge/protocol';
import { describeError, useT } from '../i18n';
import { ErrorNotice, Field, Icon, Spinner } from '../ui';
import { ReasoningSelect } from './AddCustomService';

/** Stores every typed key field of a provider and returns the provider as it is afterwards. */
export type SaveKeys = () => Promise<Provider>;

/**
 * Key entry and test for one provider: one field per credential it needs (most have one API key;
 * some, like Baidu or Tencent OCR, need an id and a secret). Keys go to the host credential store and
 * are never read back: after saving, the page only knows that they are present. onPending receives
 * a save function while every field is filled and not yet saved, so the caller can save on Start.
 */
export function ServiceKey(props: {
  provider: Provider;
  sourceLanguage: string;
  targetLanguage: string;
  onProvider: (provider: Provider) => void;
  onPending?: (save: SaveKeys | null) => void;
}) {
  const t = useT();
  const { provider, onPending } = props;
  const [secrets, setSecrets] = useState<Record<string, string>>({});
  const [busy, setBusy] = useState<'save' | 'clear' | 'test' | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [test, setTest] = useState<ProviderTestResult | null>(null);
  const [replacing, setReplacing] = useState(false);
  const credential = provider.credentials[0] ?? null;
  const hasKey = provider.credentials.length > 0 && provider.credentials.every((c) => c.present);
  const editing = credential !== null && (!hasKey || replacing);
  // A replacement re-enters every field; a first setup only the ones still missing.
  const fields = provider.credentials.filter((c) => replacing || !c.present);
  const filled = editing && fields.every((c) => secrets[c.referenceId]?.trim());

  const storeKeys: SaveKeys = async () => {
    let next = provider;
    for (const c of fields)
      next = await call('providers.setKey', { providerId: provider.id, referenceId: c.referenceId, secret: secrets[c.referenceId] });
    setSecrets({});
    setReplacing(false);
    setTest(null);
    props.onProvider(next);
    return next;
  };

  useEffect(() => {
    onPending?.(filled ? storeKeys : null);
    // storeKeys reads the current secrets; it changes exactly when they do.
  }, [filled, secrets, onPending]);
  useEffect(() => () => onPending?.(null), [onPending]);

  const run = async (kind: 'save' | 'clear' | 'test', action: () => Promise<void>) => {
    setBusy(kind);
    setError(null);
    try {
      await action();
    } catch (e) {
      setError(errorCode(e));
    } finally {
      setBusy(null);
    }
  };

  const save = () =>
    run('save', async () => {
      await storeKeys();
    });

  const clear = () =>
    run('clear', async () => {
      props.onProvider(await call('providers.clearKey', { providerId: provider.id, referenceId: null }));
      setTest(null);
    });

  const runTest = () =>
    run('test', async () => {
      setTest(
        await call('providers.test', {
          providerId: provider.id,
          sourceLanguage: props.sourceLanguage,
          targetLanguage: props.targetLanguage,
        }),
      );
    });

  return (
    <div style={{ display: 'grid', gap: 12 }}>
      {editing ? (
        <form
          className="key-row"
          onSubmit={(event) => {
            event.preventDefault();
            if (filled) void save();
          }}
        >
          {fields.map((c) => (
            <div className="field" key={c.referenceId}>
              <label htmlFor={`key-${provider.id}-${c.referenceId}`}>
                {provider.credentials.length === 1 ? t('step3.apiKey') : c.name} · {provider.name}
              </label>
              <input
                id={`key-${provider.id}-${c.referenceId}`}
                className="input"
                type="password"
                autoComplete="off"
                spellCheck={false}
                value={secrets[c.referenceId] ?? ''}
                onChange={(event) => setSecrets({ ...secrets, [c.referenceId]: event.target.value })}
                placeholder="••••••••••••"
              />
            </div>
          ))}
          <button className="btn btn-primary" type="submit" disabled={!filled || busy !== null}>
            {busy === 'save' && <Spinner />}
            {t('step3.saveKey')}
          </button>
          {replacing && (
            <button className="btn btn-quiet" type="button" onClick={() => setReplacing(false)}>
              {t('cancel')}
            </button>
          )}
        </form>
      ) : (
        <div className="row-actions" style={{ alignItems: 'center' }}>
          {credential && (
            <span className="pill ok" data-testid="key-saved">
              {t('step3.keySaved')}
            </span>
          )}
          <button className="btn" onClick={runTest} disabled={busy !== null || !provider.ready}>
            {busy === 'test' ? <Spinner /> : null}
            {busy === 'test' ? t('step3.testing') : t('step3.test')}
          </button>
          {credential && (
            <>
              <button className="btn btn-quiet" onClick={() => setReplacing(true)}>
                {t('services.replaceKey')}
              </button>
              <button className="btn btn-quiet btn-danger" onClick={clear} disabled={busy !== null}>
                {t('services.clearKey')}
              </button>
            </>
          )}
        </div>
      )}
      {test && (
        <div className={`notice ${test.ok ? 'ok' : 'error'}`} role="status" data-testid="test-result">
          {test.ok ? (
            <>
              {Icon.check} {t('step3.testOk', { text: test.text ?? '', ms: test.latencyMs ?? 0 })}
            </>
          ) : (
            describeError(t, test.errorCode ?? 'provider.testFailed')
          )}
        </div>
      )}
      <ErrorNotice code={error} />
    </div>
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
export function ProviderConnection({ provider, onProvider }: { provider: Provider; onProvider: (p: Provider) => void }) {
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
