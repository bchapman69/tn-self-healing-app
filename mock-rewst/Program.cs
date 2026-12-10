var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<MockState>();

var app = builder.Build();
app.MapMockRewst();
app.Run();

// Lets the test project host the app in-process.
public partial class Program;
