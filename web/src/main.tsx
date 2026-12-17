import React from "react";
import { createRoot } from "react-dom/client";
import { App } from "./App";
import "./styles.css";
import { applyMotionPref } from "./motion";

applyMotionPref();

createRoot(document.getElementById("root")!).render(<React.StrictMode><App /></React.StrictMode>);
