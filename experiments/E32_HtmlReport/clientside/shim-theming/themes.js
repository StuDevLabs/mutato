import { createThemeCollection } from '../node_modules/@pierre/theming/dist/modules/createThemeCollection.js';
import { createTheme } from '../node_modules/@pierre/theming/dist/modules/createTheme.js';
const two = [
  createTheme({ name: 'pierre-dark',  displayName: 'Pierre Dark',  colorScheme: 'dark',  collection: 'pierre', load: () => import('@pierre/theme/pierre-dark') }),
  createTheme({ name: 'pierre-light', displayName: 'Pierre Light', colorScheme: 'light', collection: 'pierre', load: () => import('@pierre/theme/pierre-light') }),
];
export const pierreThemes = createThemeCollection({ themes: two });
export const shikiThemes = createThemeCollection({ themes: [] });
export const themes = createThemeCollection({ themes: two });
export { createTheme };
