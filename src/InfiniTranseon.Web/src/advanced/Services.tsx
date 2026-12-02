import { useEffect, useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { Provider } from '../bridge/protocol';
import { useT } from '../i18n';
import { AddCustomService } from '../flow/AddCustomService';
import { ProviderConnection, ServiceKey } from '../flow/ServiceKey';
import { ErrorNotice, Modal, Spinner } from '../ui';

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
