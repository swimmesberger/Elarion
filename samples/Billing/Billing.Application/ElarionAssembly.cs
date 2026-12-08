// Generation is on because the assembly references Elarion (ADR-0152). The pipeline's stages are the framework's; the
// assembly's own decorator (LoggingDecorator) attaches itself with [HandlerDecorator]. Each handler declares its own
// errors as the cases of its result (ADR-0170), so nothing is declared here.
