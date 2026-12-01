// Hoshiv.Worker — optional Split Host worker.
// Hosts the orchestration execution pump, outbox dispatch and recovery. It is a deployment option,
// not a business microservice: it references the same module projects and contracts as Hoshiv.Host.
// See docs/modules/agents-orchestration/orchestration/recovery-and-checkpointing.md.

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.Run();
