var app = Platform.Api.Api.Build(args);
// Found before it runs, because running ends with the app disposed.
var worker = Platform.Api.Api.Worker(app);
await app.RunAsync();
return Platform.Api.Api.ExitCode(worker);
