using NUnitLite;

if (args is ["soak" or "control" or "power" or "check", ..])
    return ReFSBees.Test.Soak.Run(args);

return new AutoRun().Execute(args);