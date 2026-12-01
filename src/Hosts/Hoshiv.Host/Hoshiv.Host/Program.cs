// Hoshiv.Host — All-in-One host.
// Composition root for the modular monolith: module registrations, REST API, Blazor Web App,
// and the in-process orchestration pump. Implementation begins in Phase 1; see
// docs/modules/agents-orchestration/ARCHITECTURE-REVIEW.md section 9 for the implementation order.

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.Run();
