import { render } from "solid-js/web";
import App from "./App";
import { bootstrapDesktop } from "./lib/desktop";
import { applySavedEndpoint } from "./lib/connection";
import "./styles/global.css";

const root = document.getElementById("root");
if (!root) {
  throw new Error("missing #root element");
}

async function start() {
  try {
    const desktop = await bootstrapDesktop();
    // Browser builds honor a user-pinned remote node before the first REST or
    // WebSocket request. Desktop bootstrap already applied its injected endpoint
    // and any user override.
    if (!desktop) applySavedEndpoint();
  } catch (error) {
    // Browser mode is the default; a failed Tauri bootstrap should still show
    // an actionable error instead of leaving a blank window.
    console.error("desktop bootstrap failed", error);
    applySavedEndpoint();
  }
  render(() => <App />, root as HTMLElement);
}

void start();
