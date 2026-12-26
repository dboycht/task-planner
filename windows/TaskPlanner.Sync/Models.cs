namespace TaskPlanner.Sync;

public sealed class ReminderPoint
{
    public string Anchor { get; set; } = "DUE";
    public int OffsetMinutes { get; set; }
}

public sealed class TaskDto
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Status { get; set; } = "TODO";
    public int Priority { get; set; } = 50;
    public long? StartTime { get; set; }
    public long? DueTime { get; set; }
    public long? CompletedAt { get; set; }
    public List<string> Tags { get; set; } = new();
    public List<ReminderPoint> ReminderPolicy { get; set; } = new();
    public string? RecurRule { get; set; }
    public string? RecurGroup { get; set; }
    public string? TimeZone { get; set; }
    public long Version { get; set; }
    public long UpdatedAt { get; set; }
    public long CreatedAt { get; set; }
    public bool Deleted { get; set; }
}

public sealed class LoginResult
{
    public string Token { get; set; } = "";
    public long ExpiresAt { get; set; }
    public string DatabaseId { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string Subject { get; set; } = "";
}

public sealed class ChangePage
{
    public List<TaskDto> Changes { get; set; } = new();
    public long Cursor { get; set; }
    public bool HasMore { get; set; }
    public string DatabaseId { get; set; } = "";
}

public sealed class PendingOperation
{
    public string OperationId { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string Method { get; set; } = "";
    public long BaseVersion { get; set; }
    public string RequestJson { get; set; } = "";
    public long CreatedAt { get; set; }
}

public sealed class TaskConflict
{
    public string TaskId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Message { get; set; } = "";
    public TaskDto? Remote { get; set; }
    public long RecordedAt { get; set; }
}

public sealed class ApiException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }
    public TaskDto? Current { get; }

    public ApiException(int statusCode, string errorCode, TaskDto? current = null)
        : base($"HTTP {statusCode}: {errorCode}")
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        Current = current;
    }
}
