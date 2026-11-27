namespace DataLoader.Core.Dispatcher;

// Ids are fixed by sql/Core/010's lookup seeds (DispatcherIdsTests pins them). Never renumber.

public enum RunRequestType : byte { Scheduled = 1, CatchUp = 2, OnDemand = 3 }

public enum RunRequestStatus : byte { Queued = 1, Started = 2, Skipped = 3, Failed = 4 }

public enum ScheduleSource : byte { TaskScheduler = 1, Dispatcher = 2 }
