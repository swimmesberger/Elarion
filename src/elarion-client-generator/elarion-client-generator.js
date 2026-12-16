#!/usr/bin/env node
// The command's entry. It exists before the build, so a workspace that installs this package from source links the
// command at install time and can run it once `npm run build` has compiled dist/ (ADR-0214: a UI package generates its
// client in the application's build). The command itself is dist/cli.js.
import "./dist/cli.js"
