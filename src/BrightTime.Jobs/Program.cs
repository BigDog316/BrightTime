using BrightTime.Jobs;

// The background worker host. It shares every module with the API host but exposes no HTTP
// surface, so a job cannot be triggered from outside.
HostApplicationBuilder builder = Host.CreateApplicationBuilder(args.Length > 0 && args[0] == ReplayErasuresCommand.Verb ? args[1..] : args);

builder.Services.AddBrightTimeWorker(builder.Configuration, builder.Environment);

// Fail at startup, not on the first job, if a handler's dependencies are not registered.
builder.Services.Configure<ServiceProviderOptions>(o =>
{
    o.ValidateOnBuild = true;
    o.ValidateScopes = true;
});

IHost host = builder.Build();

// After a restore (D173): book every ledgered deletion this database lacks, then exit.
if (args.Length > 0 && args[0] == ReplayErasuresCommand.Verb)
{
    return await ReplayErasuresCommand.RunAsync(host.Services, builder.Configuration, args[1..]).ConfigureAwait(false);
}

await host.RunAsync().ConfigureAwait(false);
return 0;
