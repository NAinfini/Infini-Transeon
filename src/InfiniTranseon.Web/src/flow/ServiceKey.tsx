import { useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { Provider, ProviderTestResult } from '../bridge/protocol';
import { describeError, useT } from '../i18n';
import { ErrorNotice, Icon, Spinner } from '../ui';

/**
 * Key entry and test for one provider. The key goes to the host credential store and is never read
 * back: after saving, the page only knows that it is present.
 */
export function ServiceKey(props: {
  provider: Provider;
  sourceLanguage: string;
  targetLanguage: string;
  onProvider: (provider: Provider) => void;
}) {
  const t = useT();
  const { provider } = props;
  const [secret, setSecret] = useState('');
  const [busy, setBusy] = useState<'save' | 'clear' | 'test' | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [test, setTest] = useState<ProviderTestResult | null>(null);
  const [replacing, setReplacing] = useState(false);
  const credential = provider.credentials[0] ?? null;
  const hasKey = provider.credentials.length > 0 && provider.credentials.every((c) => c.present);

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
      const next = await call('providers.setKey', {
        providerId: provider.id,
        referenceId: credential?.referenceId ?? null,
        secret,
      });
      setSecret('');
      setReplacing(false);
      setTest(null);
      props.onProvider(next);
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
      {credential && (!hasKey || replacing) ? (
        <form
          className="key-row"
          onSubmit={(event) => {
            event.preventDefault();
            if (secret.trim()) void save();
          }}
        >
          <div className="field">
            <label htmlFor={`key-${provider.id}`}>
              {t('step3.apiKey')} · {provider.name}
            </label>
            <input
              id={`key-${provider.id}`}
              className="input"
              type="password"
              autoComplete="off"
              spellCheck={false}
              value={secret}
              onChange={(event) => setSecret(event.target.value)}
              placeholder="••••••••••••"
            />
          </div>
          <button className="btn btn-primary" type="submit" disabled={!secret.trim() || busy !== null}>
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
