import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { App } from './app/App'
import { installErrorReporting } from './lib/errorReporting'
import { installLongPress, lacksLongPressMenu } from './lib/longPress'
import './styles/global.css'

installErrorReporting()
if (lacksLongPressMenu()) {
  installLongPress()
}

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
)
