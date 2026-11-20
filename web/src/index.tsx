import { render } from "solid-js/web";
import App from "./App";
import { bootstrapDesktop } from "./lib/desktop";
import "./styles/global.css";

const root = document.getElementById("root");
if (!root) {
  throw new Error("missing #root element");
}

async function start() {
  try {
    await bootstrapDesktop();
  } catch (error) {
    // Browser mode is the default; a failed Tauri bootstrap should still show
    // an actionable error instead of leaving a blank window.
    console.error("desktop bootstrap failed", error);
  }
  render(() => <App />, root as HTMLElement);
}

void start();
