import { render } from 'preact';
import '@fontsource-variable/outfit';
import './styles.css';
import { App } from './App.tsx';
import { applyTheme } from './components/Theme.tsx';
import { startPolling } from './store.ts';

applyTheme();
render(<App />, document.getElementById('app')!);
startPolling();
