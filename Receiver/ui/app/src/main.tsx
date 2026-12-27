import { render } from 'preact';
import '@fontsource-variable/outfit';
import './styles.css';
import './dashboard.css';
import { App } from './App.tsx';
import { applyTheme } from './components/Theme.tsx';
import { watchBrowserLanguage } from './i18n.ts';
import { startPolling } from './store.ts';

applyTheme();
watchBrowserLanguage();
render(<App />, document.getElementById('app')!);
startPolling();
