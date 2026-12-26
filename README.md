# Giro

**An event-driven multi-enterprise AI sales & booking API built with .NET 10 Clean Architecture, Google Gemini AI Studio (free tier), PostgreSQL, RabbitMQ, and Stripe / Mercado Pago / PayPal.**

Each enterprise customizes its own AI sales representative, catalog (products, trips, hotels, services, or appointments), schedule slots, and payment provider credentials. The AI agent handles discovery, availability checks, order creation, slot reservation, and checkout link generation — **so the enterprise's only activity is receiving the payment.**

---

## Architecture

```mermaid
flowchart LR
    Customer["Customer / Channel"] -->|POST /agent/chat| Api["Giro.Api (.NET 10)"]
    Api --> Gemini["Gemini AI Studio<br/>(v1beta function calling)"]
    Gemini -->|tool calls| Sales["SalesWorkflowService"]
    Sales -->|Atomic hold + Outbox| Pg[("PostgreSQL 17")]

    Stripe["Stripe / Mercado Pago / PayPal"] -->|Webhook| Api
    Api -->|PaymentApproved / Failed| Pg

    Outbox["OutboxPublisherWorker"] -->|Poll & confirm| Pg
    Outbox -->|Topic exchange: giro.events| Rmq["RabbitMQ 4"]
    Rmq -->|giro.events.worker| Consumer["RabbitMqEventConsumerWorker"]
    Consumer -->|Mark Paid & Confirm Booking| Pg
    Consumer -->|Signed Webhook| Enterprise["Enterprise System<br/>(Receive Payment)"]
```

### Solution Layout

```text
Giro-app/
├── Giro.slnx
├── Directory.Build.props / Directory.Packages.props
├── docker-compose.yml            # PostgreSQL 17 + RabbitMQ 4 Management + Giro API
├── Dockerfile
├── src/
│   ├── Giro.Domain/              # Zero-dependency entities, enums, domain events
│   ├── Giro.Application/         # Use cases, AI tool definitions, event handlers
│   ├── Giro.Infrastructure/      # EF Core + Npgsql, Outbox + RabbitMQ 7.x, Gemini client, Stripe/MercadoPago/PayPal gateways, DataProtection
│   └── Giro.Api/                 # Minimal API endpoints, OpenAPI + Scalar docs, ProblemDetails
└── tests/
    └── Giro.Application.Tests/   # xUnit tests for sales hold, event handlers & webhook signatures
```

---

## Quickstart (Docker Compose)

1. Copy `.env.example` to `.env` and add your free [Google AI Studio API key](https://aistudio.google.com/apikey):
   ```bash
   cp .env.example .env
   ```
2. Start PostgreSQL, RabbitMQ, and the API:
   ```bash
   docker compose up --build
   ```
3. Open the interactive API docs (Scalar):
   - **API Docs**: `http://localhost:8080/scalar/v1`
   - **RabbitMQ Management**: `http://localhost:15672` (`giro` / `giro_dev_password`)
   - **Health Check**: `http://localhost:8080/health`

### Run Unit Tests Locally

```bash
dotnet test Giro.slnx
```

> **Free-tier Gemini models**: Default is `gemini-2.5-flash`, configurable globally via `GEMINI_DEFAULT_MODEL` or per-enterprise via `PUT /api/enterprises/{slug}/agent` (e.g., `gemini-2.5-flash`, `gemini-3.5-flash-lite`, `gemini-3.6-flash` — whichever flash/lite model is enabled on your AI Studio free-tier key).

---

## End-to-End Walkthrough

### 1. Register an Enterprise

```bash
curl -X POST http://localhost:8080/api/enterprises \
  -H "Content-Type: application/json" \
  -d '{
    "name": "Vista Travels",
    "slug": "vista-travels",
    "defaultCurrency": "USD",
    "timezone": "America/Sao_Paulo",
    "defaultPaymentProvider": "Stripe",
    "notificationWebhookUrl": "https://your-enterprise.example/giro-events",
    "webhookSigningSecret": "my-signing-secret"
  }'
```

### 2. Customize the AI Agent

```bash
curl -X PUT http://localhost:8080/api/enterprises/vista-travels/agent \
  -H "Content-Type: application/json" \
  -d '{
    "agentName": "Luna",
    "persona": "Warm, expert travel concierge who helps travelers pick the best tour and book effortlessly.",
    "systemInstructions": "Always highlight what is included in the tour. Confirm customer full name, email, and preferred departure slot before generating the payment link.",
    "modelName": "gemini-2.5-flash",
    "temperature": 0.4,
    "language": "en",
    "bookingPolicy": "Free cancellation up to 48 hours before departure."
  }'
```

### 3. Configure Payment Providers (Encrypted at Rest)

Each enterprise can enable any combination of **Stripe**, **Mercado Pago**, and **PayPal**:

```bash
# Stripe
curl -X PUT http://localhost:8080/api/enterprises/vista-travels/payments \
  -H "Content-Type: application/json" \
  -d '{
    "provider": "Stripe",
    "isEnabled": true,
    "useSandbox": true,
    "credentials": { "secretKey": "sk_test_..." },
    "webhookSecret": "whsec_..."
  }'

# Mercado Pago
curl -X PUT http://localhost:8080/api/enterprises/vista-travels/payments \
  -H "Content-Type: application/json" \
  -d '{
    "provider": "MercadoPago",
    "isEnabled": true,
    "useSandbox": true,
    "credentials": { "accessToken": "TEST-..." },
    "webhookSecret": "your-mp-webhook-secret"
  }'

# PayPal
curl -X PUT http://localhost:8080/api/enterprises/vista-travels/payments \
  -H "Content-Type: application/json" \
  -d '{
    "provider": "PayPal",
    "isEnabled": true,
    "useSandbox": true,
    "credentials": { "clientId": "...", "clientSecret": "..." },
    "externalWebhookId": "your-paypal-webhook-id"
  }'
```

### 4. Add a Custom Product / Trip / Hotel & Schedule Slot

```bash
curl -X POST http://localhost:8080/api/enterprises/vista-travels/offerings \
  -H "Content-Type: application/json" \
  -d '{
    "type": "Trip",
    "sku": "RIO-3D",
    "name": "Rio de Janeiro 3-Day Escape",
    "description": "Guided tour of Christ the Redeemer, Sugarloaf, and Copacabana with breakfast.",
    "basePrice": 450.00,
    "currency": "USD",
    "requiresScheduling": true,
    "customAttributes": {
      "includes": ["Airport transfer", "Breakfast", "Bilingual guide"],
      "durationDays": 3
    }
  }'

# Add a bookable slot using the returned offering ID:
curl -X POST http://localhost:8080/api/enterprises/vista-travels/offerings/<OFFERING_ID>/slots \
  -H "Content-Type: application/json" \
  -d '{
    "startAtUtc": "2027-01-15T12:00:00Z",
    "endAtUtc": "2027-01-18T18:00:00Z",
    "capacity": 8,
    "priceOverride": 420.00,
    "label": "January Mid-Month Group"
  }'
```

### 5. Chat with the AI Agent

```bash
curl -X POST http://localhost:8080/api/enterprises/vista-travels/agent/chat \
  -H "Content-Type: application/json" \
  -d '{
    "message": "Hi! What trips do you have available in January? I want to book 2 spots for Ana Silva (ana@example.com)."
  }'
```

The agent uses Gemini function calling (`list_offerings`, `check_availability`, `create_order_and_payment_link`) to reserve the slot atomically and return a live checkout URL from Stripe, Mercado Pago, or PayPal.

### 6. Automatic Payment Webhooks & Event Flow

Point each provider's webhook URL to:
- `POST /api/webhooks/{enterpriseSlug}/stripe`
- `POST /api/webhooks/{enterpriseSlug}/mercadopago`
- `POST /api/webhooks/{enterpriseSlug}/paypal`

When payment succeeds:
1. The webhook handler verifies the signature/status and stores `PaymentApprovedEvent` inside PostgreSQL's `outbox_messages` table.
2. `OutboxPublisherWorker` publishes it to RabbitMQ (`giro.events`, routing key `payment.approved`).
3. `RabbitMqEventConsumerWorker` consumes it idempotently, marks the order `Scheduled` (or `Paid`), confirms the `Booking`, and sends a signed `sale.paid_and_scheduled` webhook to the enterprise.
4. If payment fails/expires, `PaymentFailedEventHandler` cancels the order and automatically releases the reserved stock and schedule slot.

---

## Production Hardening Next Steps

- Add authentication/RBAC for enterprise management endpoints (API keys / JWT).
- Generate formal EF Core migrations (`dotnet ef migrations add InitialCreate`) instead of `EnsureCreatedAsync` for production deployments.
- Add a background expiration worker to release tentative bookings whose checkout sessions are never paid or abandoned without a webhook.
