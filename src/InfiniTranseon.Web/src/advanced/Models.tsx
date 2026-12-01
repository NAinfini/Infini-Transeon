import { useEffect, useState } from 'react';
import { call, errorCode, on } from '../bridge/client';
import type { LocalModel, LocalModels, ModelProgress } from '../bridge/protocol';
import { useT, type MessageKey } from '../i18n';
import { ErrorNotice, Modal, Spinner } from '../ui';

const bytes = (value: number) => {
  const units = ['B', 'KB', 'MB', 'GB'];
  let n = value;
  let unit = 0;
  while (n >= 1024 && unit < units.length - 1) {
    n /= 1024;
    unit++;
  }
  return `${n.toFixed(unit === 0 ? 0 : 1)} ${units[unit]}`;
};

/** Local translation and OCR packages: download (after confirming size and licence), progress, cancel, remove. */
export function ModelsSection() {
  const t = useT();
  const [view, setView] = useState<LocalModels | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [confirm, setConfirm] = useState<{ model: LocalModel; action: 'install' | 'remove' } | null>(null);
  const [busy, setBusy] = useState<LocalModel | null>(null);
  const [progress, setProgress] = useState<ModelProgress | null>(null);

  useEffect(() => {
    call('models.list', {})
      .then(setView)
      .catch((e) => setError(errorCode(e)));
    return on('models.progress', setProgress);
  }, []);

  if (!view) return error ? <ErrorNotice code={error} /> : <Spinner />;

  const run = async (model: LocalModel, action: 'install' | 'remove') => {
    setConfirm(null);
    setBusy(model);
    setProgress(null);
    setError(null);
    try {
      setView(await call(action === 'install' ? 'models.install' : 'models.remove', { modelId: model.modelId, version: model.version }));
    } catch (e) {
      setError(errorCode(e));
    } finally {
      setBusy(null);
      setProgress(null);
    }
  };

  const groups = (['translation', 'ocr'] as const).map((kind) => [kind, view.models.filter((m) => m.kind === kind)] as const);
  return (
    <>
      <section className="card adv-section">
        <p className="muted">{t('models.hint')}</p>
        {view.strictOffline && <div className="notice warn">{t('models.offline')}</div>}
        {view.catalogState === 'missing' && <div className="notice">{t('models.catalogMissing')}</div>}
        {view.catalogState === 'invalid' && (
          <div className="notice error">{t('models.catalogInvalid', { problem: view.problem ?? '' })}</div>
        )}
        {view.catalogState === 'available' && view.models.length === 0 && <p className="muted">{t('models.empty')}</p>}
        <ErrorNotice code={error} />
      </section>
      {groups
        .filter(([, list]) => list.length > 0)
        .map(([kind, list]) => (
          <section className="card adv-section" key={kind} aria-labelledby={`models-${kind}`}>
            <h2 id={`models-${kind}`}>{t(`models.${kind}`)}</h2>
            <ul className="list">
              {list.map((m) => {
                const running = busy?.modelId === m.modelId && busy.version === m.version;
                const p = running && progress?.modelId === m.modelId ? progress : null;
                const percent = p && p.totalBytes > 0 ? Math.round((p.bytesReceived * 100) / p.totalBytes) : 0;
                return (
                  <li key={`${m.modelId}@${m.version}`} style={{ flexWrap: 'wrap' }}>
                    <div className="grow">
                      <div style={{ fontWeight: 600 }}>
                        {m.name} <span className="subtle">{m.version}</span>
                      </div>
                      <div className="subtle">
                        {bytes(m.downloadBytes)} · {m.license}
                        {m.sourceLanguages.length > 0 &&
                          ` · ${m.sourceLanguages.join(', ')}${m.targetLanguages.length > 0 ? ` → ${m.targetLanguages.join(', ')}` : ''}`}
                      </div>
                    </div>
                    <span className={`pill ${m.state === 'installed' ? 'ok' : m.state === 'corrupt' ? 'bad' : m.state === 'notInstalled' ? '' : 'warn'}`}>
                      {t(`models.state.${m.state}` as MessageKey)}
                    </span>
                    {running ? (
                      <button className="btn btn-small" onClick={() => call('models.cancel', {})}>
                        {t('models.cancel')}
                      </button>
                    ) : m.canInstall ? (
                      <button className="btn btn-small btn-primary" disabled={busy !== null} onClick={() => setConfirm({ model: m, action: 'install' })}>
                        {t('models.download')}
                      </button>
                    ) : m.canRemove ? (
                      <button className="btn btn-small btn-quiet btn-danger" disabled={busy !== null} onClick={() => setConfirm({ model: m, action: 'remove' })}>
                        {t('models.remove')}
                      </button>
                    ) : null}
                    {running && (
                      <div style={{ flexBasis: '100%', display: 'grid', gap: 4 }} role="status" data-testid="model-progress">
                        <progress className="progress" max={100} value={percent} />
                        <span className="subtle">
                          {p
                            ? `${t('models.progress', {
                                done: bytes(p.bytesReceived),
                                total: bytes(p.totalBytes),
                                percent,
                                files: p.completedFiles,
                                totalFiles: p.totalFiles,
                              })} · ${p.file}`
                            : <Spinner />}
                        </span>
                      </div>
                    )}
                  </li>
                );
              })}
            </ul>
          </section>
        ))}

      <Modal
        open={confirm !== null}
        title={
          confirm?.action === 'remove'
            ? t('models.removeTitle', { name: confirm.model.name })
            : t('models.downloadTitle', { name: confirm?.model.name ?? '' })
        }
        onClose={() => setConfirm(null)}
        actions={
          <>
            <button className="btn" autoFocus onClick={() => setConfirm(null)}>
              {t('cancel')}
            </button>
            <button className="btn btn-primary" onClick={() => confirm && run(confirm.model, confirm.action)}>
              {confirm?.action === 'remove' ? t('models.remove') : t('models.download')}
            </button>
          </>
        }
      >
        {confirm && (
          <p className="muted">
            {confirm.action === 'remove'
              ? t('models.removeBody')
              : t('models.downloadBody', {
                  size: bytes(confirm.model.downloadBytes),
                  license: confirm.model.license,
                  runtime: confirm.model.runtime,
                })}
          </p>
        )}
      </Modal>
    </>
  );
}
