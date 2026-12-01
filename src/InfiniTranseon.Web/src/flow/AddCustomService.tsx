import { useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { Provider, ReasoningEffort } from '../bridge/protocol';
import { useT } from '../i18n';
import { ErrorNotice, Field, Modal, Spinner } from '../ui';

export function ReasoningSelect(props: { id: string; value: ReasoningEffort | null; onChange: (value: ReasoningEffort | null) => void }) {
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

/** The "Add an OpenAI-compatible service" dialog, used by step 3 and by Advanced → Services. */
export function AddCustomService(props: { onClose: () => void; onAdded: (provider: Provider) => void }) {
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
