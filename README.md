# Alcovia: zero-touch onboarding and engagement engine

ASP.NET Core 8 API (with its background workers in the same process) and a React admin panel, parent form and student-app simulator. SQLite by default; Postgres through config.

## Run it

Needs the .NET 8 SDK and Node 20+.

```bash
cd backend/src/Alcovia.Api && dotnet run        # API on :5080 (Swagger at /swagger), seeds demo data
cd frontend && npm install && npm run dev        # web on :5173, proxies /api
cd backend && dotnet test                         # quiet hours, idempotency, ladder, fallback, crash recovery, sessions
```

Open http://localhost:5173 and sign in as `admin@alcovia.test` / `admin123` (CRO: `priya.cro@alcovia.test` / `cro123`). **Demo tools** sends a signed Razorpay webhook 3 times at once and moves the clock. Set it to 19:30 IST and the first reminder (due 23:30) moves to 08:00–08:20. The **Outbox** has the parent's form link and the app link; the app login code is `123456`. For Postgres: `docker compose up -d postgres`, then run with `ASPNETCORE_ENVIRONMENT=Postgres`.

**Hosting.** API: any always-on Docker host (e.g. Railway) from `backend/`, with a volume at `/app/Data` (database and link keys). Set `App__WebBaseUrl`, `App__ApiBaseUrl`, `Jwt__SigningKey` and `Razorpay__WebhookSecret`; it listens on `$PORT`, and `/health/ready` is the health check. Web: Vercel (or any static host) from `frontend/` with `VITE_API_URL` set to the API URL; `vercel.json` routes app pages to `index.html`.

**Real messages.** Without credentials every channel is mocked and shows in the Outbox. Gmail email: set `Providers__Smtp__Username` (the Gmail address) and `Providers__Smtp__Password` (a Google app password). Twilio SMS: set `Providers__Twilio__AccountSid`, `Providers__Twilio__AuthToken` and `Providers__Twilio__From` (your Twilio number). WhatsApp then switches off and parents get SMS + email. Delivery receipts arrive at `/api/v1/webhooks/twilio` when `App__ApiBaseUrl` is a public https URL. Each channel can be forced with `Providers__Email__Mode`, `Providers__Sms__Mode` or `Providers__WhatsApp__Mode` = `Mock` or `Off`.

## Assumptions

- One parent per student. A payment for a student already in the pipeline (same parent phone and name) is recorded as a conversion and does not restart onboarding.
- Sending window 08:00–20:00 IST, so 08:00 is allowed and 20:00 is not. A message due outside it is never dropped: it goes at the next 08:00 plus a 0–20 min spread.
- 6 reminders per stage, 4 h apart (about 2 days inside the window). The CRO gets a copy of each and is asked to call at #3. After #6 the student is escalated and automated reminders stop until the CRO resolves it. All of this can be changed in Settings.
- "Installed" means the first successful app login (OTP on the parent's or student's number). A click on the tracked APK link is only a signal.
- Stage 6: a missing daily log nudges the student at 19:00 and the parent the next morning, and 3 missed days escalate to the CRO. A class or mentor session reminds the student and parent 2 h before. If it isn't marked attended 30 min after the start, it is marked missed and the student, parent and CRO are told. Sessions would come from the class calendar; for now ops add them on the student page.
- Razorpay and WhatsApp are mocked; email (Gmail SMTP) and SMS (Twilio) are real once configured. In mock mode, numbers starting +91000 and emails containing "bounce" fail on purpose. A Twilio trial only texts numbers verified in the Twilio console.
- The demo clock only moves forward. JWTs use real time. CROs can do everything except edit settings, templates and the question flow.
