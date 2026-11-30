import { serve } from "@hono/node-server";
import { Hono } from "hono";
import { registerStaticRoutes } from "./static-serving.js";
import { auth } from "./auth.js";
import { bankAccountsRouter } from "./bank_accounts.js";
import { realEstateRouter } from "./real_estate.js";
import { twelveDataSettingsRouter } from "./twelve-data-settings.js";
import { startBrowserRuntimeCheck } from "./browser-runtime-check.js";

import {
  checkDatabase,
  closeDatabase,
  runMigrations,
} from "./database.js";

const app: Hono = new Hono();
const port: number = Number(process.env["PORT"] ?? 3000);

app.get("/api/health", async (context) => {
  await checkDatabase();
  return context.json({ status: "ok" });
});

app.all("/api/auth/*", (context) => auth.handler(context.req.raw));
app.route("/api/accounts", bankAccountsRouter);
app.route("/api/real-estate", realEstateRouter);
app.route("/api/settings/twelve-data", twelveDataSettingsRouter);
app.all("/api", context => context.json({ error: "API endpoint not found." }, 404));
app.all("/api/*", context => context.json({ error: "API endpoint not found." }, 404));
registerStaticRoutes(app);

async function startServer(): Promise<void> {
  await runMigrations();

  const server = serve({
    fetch: app.fetch,
    hostname: "0.0.0.0",
    port,
  });
  const browserCheck = startBrowserRuntimeCheck();

  const shutdown = async (): Promise<void> => {
    browserCheck.stop();
    server.close();
    await browserCheck.completed;
    await closeDatabase();
  };

  process.once("SIGINT", (): void => {
    void shutdown();
  });
  process.once("SIGTERM", (): void => {
    void shutdown();
  });
}

void startServer();
