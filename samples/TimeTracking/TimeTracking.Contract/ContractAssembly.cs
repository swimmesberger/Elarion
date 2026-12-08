using Elarion.Abstractions.Modules;

// This assembly is the export of the TimeTracking module: every public type here is its contract. A module that
// injects one of them depends on TimeTracking without saying so (ADR-0140).
[assembly: ModuleContracts("TimeTracking")]

// The read half of the export (ADR-0171): the relations of the time_tracking schema other modules may read and join in
// the application's one database. A module that references this assembly sees the surface, and a module that reads it
// depends on TimeTracking; every other relation of the schema stays private.
[assembly: ReadSurface("time_tracking.booked_hours")]
