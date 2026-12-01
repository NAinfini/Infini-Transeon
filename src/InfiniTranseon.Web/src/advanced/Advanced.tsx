import { useState } from 'react';
import { useT, type MessageKey } from '../i18n';
import { ProfilesSection } from './Profiles';
import { ServicesSection } from './Services';
import { ModelsSection } from './Models';
import { ActivitySection, GlossarySection, HistorySection } from './Records';
import { AboutSection, SettingsSection } from './Settings';

const sections = [
  ['profiles', 'adv.profiles'],
  ['services', 'adv.services'],
  ['models', 'adv.models'],
  ['history', 'adv.history'],
  ['glossary', 'adv.glossary'],
  ['activity', 'adv.activity'],
  ['settings', 'adv.settings'],
  ['about', 'adv.about'],
] as const satisfies readonly (readonly [string, MessageKey])[];

type Section = (typeof sections)[number][0];

export function Advanced() {
  const t = useT();
  const [section, setSection] = useState<Section>('profiles');
  return (
    <div className="advanced">
      <nav className="adv-nav" aria-label={t('advanced')}>
        {sections.map(([id, label]) => (
          <button key={id} aria-current={section === id ? 'page' : undefined} onClick={() => setSection(id)}>
            {t(label)}
          </button>
        ))}
      </nav>
      <div className="adv-content">
        <h1>{t(sections.find(([id]) => id === section)![1])}</h1>
        {section === 'profiles' && <ProfilesSection />}
        {section === 'services' && <ServicesSection />}
        {section === 'models' && <ModelsSection />}
        {section === 'history' && <HistorySection />}
        {section === 'glossary' && <GlossarySection />}
        {section === 'activity' && <ActivitySection />}
        {section === 'settings' && <SettingsSection />}
        {section === 'about' && <AboutSection />}
      </div>
    </div>
  );
}
