import { useEffect, useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { Provider } from '../bridge/protocol';
import { useT } from '../i18n';
import { ServiceKey } from '../flow/ServiceKey';
import { ErrorNotice, Spinner } from '../ui';

export function ServicesSection() {
  const t = useT();
  const [providers, setProviders] = useState<Provider[] | null>(null);
  const [open, setOpen] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    call('providers.list', {})
      .then(setProviders)
      .catch((e) => {
        setError(errorCode(e));
        setProviders([]);
      });
  }, []);

  if (providers === null) return <Spinner />;
  const replace = (next: Provider) => setProviders(providers.map((p) => (p.id === next.id ? next : p)));
  return (
    <section className="card adv-section">
      <ErrorNotice code={error} />
      <ul className="list">
        {providers.map((p) => (
          <li key={p.id} style={{ flexWrap: 'wrap' }}>
            <div className="grow">
              <div style={{ fontWeight: 600 }}>{p.name}</div>
              <div className="row-actions" style={{ marginTop: 4 }}>
                <span className="pill no-dot">{t(`services.${p.kind}`)}</span>
                {p.vision && <span className="pill no-dot accent">{t('services.vision')}</span>}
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
              <div style={{ flexBasis: '100%' }}>
                <ServiceKey provider={p} sourceLanguage="en" targetLanguage="zh-Hans" onProvider={replace} />
              </div>
            )}
          </li>
        ))}
      </ul>
    </section>
  );
}
