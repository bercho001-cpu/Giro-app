using System.Text.Json;
using Giro.Application.Common.Models;

namespace Giro.Application.Features.Agent;

public static class AgentToolDefinitions
{
    public static IReadOnlyList<AgentToolDeclaration> All { get; } =
    [
        Declare(
            "list_offerings",
            "List all active products, trips, hotels, services, or appointments sold by this enterprise.",
            """
            {
              "type": "OBJECT",
              "properties": {
                "type": {
                  "type": "STRING",
                  "description": "Optional filter: PhysicalProduct, DigitalProduct, Trip, Hotel, Service, Appointment"
                }
              }
            }
            """),
        Declare(
            "get_offering_details",
            "Get complete details, pricing, stock, custom attributes (variants, itinerary, room features), and policies for an offering.",
            """
            {
              "type": "OBJECT",
              "properties": {
                "offering_id": { "type": "STRING", "description": "GUID of the offering" }
              },
              "required": ["offering_id"]
            }
            """),
        Declare(
            "check_availability",
            "Check available bookable schedule slots (dates, times, remaining capacity, price override) for a trip, hotel, service, or appointment.",
            """
            {
              "type": "OBJECT",
              "properties": {
                "offering_id": { "type": "STRING", "description": "GUID of the offering" },
                "from_utc": { "type": "STRING", "description": "Optional ISO-8601 start date filter" },
                "to_utc": { "type": "STRING", "description": "Optional ISO-8601 end date filter" }
              },
              "required": ["offering_id"]
            }
            """),
        Declare(
            "create_order_and_payment_link",
            "Create a sale order, hold stock or schedule slot, and generate a payment checkout link (Stripe, MercadoPago, or PayPal). Call ONLY after confirming offering, quantity, schedule (if needed), customer name, and customer email.",
            """
            {
              "type": "OBJECT",
              "properties": {
                "offering_id": { "type": "STRING", "description": "GUID of the offering to buy or book" },
                "quantity": { "type": "INTEGER", "description": "Quantity of items, guests, nights, or tickets" },
                "customer_name": { "type": "STRING", "description": "Customer full name" },
                "customer_email": { "type": "STRING", "description": "Customer email address" },
                "customer_phone": { "type": "STRING", "description": "Optional customer phone number" },
                "schedule_slot_id": { "type": "STRING", "description": "Optional GUID of a specific bookable slot" },
                "custom_start_utc": { "type": "STRING", "description": "Optional ISO-8601 start timestamp if no slot id is used" },
                "custom_end_utc": { "type": "STRING", "description": "Optional ISO-8601 end timestamp if no slot id is used" },
                "payment_provider": { "type": "STRING", "description": "Optional: Stripe, MercadoPago, or PayPal" },
                "selected_options_json": { "type": "STRING", "description": "Optional JSON string of custom selections (e.g. room type, size, color)" },
                "notes": { "type": "STRING", "description": "Optional notes for the enterprise" }
              },
              "required": ["offering_id", "quantity", "customer_name", "customer_email"]
            }
            """),
        Declare(
            "get_order_status",
            "Check payment and booking status for an existing order ID.",
            """
            {
              "type": "OBJECT",
              "properties": {
                "order_id": { "type": "STRING", "description": "GUID of the order" }
              },
              "required": ["order_id"]
            }
            """)
    ];

    private static AgentToolDeclaration Declare(string name, string description, string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return new AgentToolDeclaration(name, description, doc.RootElement.Clone());
    }
}
