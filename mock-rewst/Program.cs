using TnSelfHealing.Api;

var app = WebApplication.CreateBuilder(args).Build();

app.MapPost("/health", () => new HealthResponse(true));

app.Run();

// Lets the test project host the app in-process.
public partial class Program;
