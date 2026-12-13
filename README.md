# Alcovia: zero-touch onboarding and engagement engine

An ASP.NET Core 8 REST API plus a React client. It takes a student from payment or trial to active app use with no manual steps. The API and its background workers run in one process. The React app holds the admin panel, the parent form and a student app simulator. The database is SQLite by default and switches to Postgres through config.

## Run it

You need the .NET 8 SDK and Node 20 or later.

```bash
# API on http://localhost:5080 (creates Data/alcovia.db and seeds demo data on first start)
cd backend/src/Alcovia.Api
dotnet run

# Web on http://localhost:5173 (proxies /api to the API)
cd frontend
npm install
npm run dev
```

Open http://localhost:5173 and sign in as **admin@alcovia.test / admin123**. A CRO login is also seeded: priya.cro@alcovia.test / cro123.

For the demo, go to **Demo tools**:
1. Click **Send signed webhook**. It delivers one Razorpay payment 3 times at once, and only one onboarding starts.
2. Jump the clock to **19:30 IST** and enroll another student. Reminder 1 falls due at 23:30, so the student page shows it moved to 08:00–08:20 IST. Advance **+12 h** and it goes out then.
3. In the **Outbox**, click the parent's form link and fill the form. Then click the app link and log in with the parent's or student's phone. The code is **123456**.
4. Answer the onboarding questions. The student becomes Active. Advance a day without logging study to see the Stage 6 nudges.

Run the tests with `cd backend && dotnet test`. They cover quiet hours, the decision engine, duplicate webhooks, the reminder ladder, channel fallback and crash recovery.

### Moving to Postgres

1. Start Postgres: `docker compose up -d postgres`.
2. Run the API with `ASPNETCORE_ENVIRONMENT=Postgres dotnet run`. This loads `appsettings.Postgres.json`. You can instead set `Database__Provider=Postgres` and `ConnectionStrings__Default=...`.
3. Before production, add real migrations:
   `dotnet ef migrations add Initial -p src/Alcovia.Infrastructure -s src/Alcovia.Api`.
   Startup applies them automatically when they exist.

The model uses no provider-specific SQL: enums are stored as text, timestamps as UTC, JSON as text, and the job claim is a conditional UPDATE. The same code therefore runs on both databases. To copy existing SQLite data across, use `pgloader sqlite://Data/alcovia.db postgresql://...`.

## Assumptions

- One parent per student. A payment for a student already in the pipeline (same parent phone and name) counts as a conversion and does not restart onboarding.
- Quiet hours are 08:00 to 20:00 IST. 08:00 is allowed and 20:00 is not. A message due outside the window is never skipped: it is sent at the next 08:00 plus a 0–20 minute spread.
- Each stage gets 6 reminders, 4 h apart, which is about 2 days. The CRO is asked to call at reminder 3. After reminder 6 the student is flagged as escalated and automated reminders stop. All of these values can be changed in Settings.
- "Installed" means the student's first successful login. A click on the tracked APK link is recorded only as a signal.
- WhatsApp, SMS, email and Razorpay are mocked behind interfaces. Phone numbers starting +91000 and emails containing "bounce" fail on purpose.
- The demo clock only moves forward. JWT expiry uses real time, so time travel doesn't log anyone out.
- CROs can do everything except edit settings, templates and the question flow.
