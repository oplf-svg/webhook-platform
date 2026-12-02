var app = Platform.Api.Api.Build(args);
await app.RunAsync();
return Platform.Api.Api.ExitCode(app);
