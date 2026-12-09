SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- Keep current users, diaries and historical meetings.
IF OBJECT_ID(N'dbo.diary_staff', N'U') IS NULL OR OBJECT_ID(N'dbo.meetings', N'U') IS NULL
    THROW 50001, 'Existing Minister Diary tables were not found.', 1;

IF COL_LENGTH('dbo.diary_staff', 'AccessLevel') IS NULL
    ALTER TABLE dbo.diary_staff ADD AccessLevel nvarchar(32) NOT NULL
        CONSTRAINT DF_DiaryStaff_AccessLevel DEFAULT N'ViewOnly';

IF COL_LENGTH('dbo.meetings', 'OverriddenByCabinetId') IS NULL
    ALTER TABLE dbo.meetings ADD OverriddenByCabinetId int NULL
        CONSTRAINT FK_Meetings_OverriddenCabinet REFERENCES dbo.cabinet_meetings(Id);

IF COL_LENGTH('dbo.meetings', 'StatusBeforeCabinet') IS NULL
    ALTER TABLE dbo.meetings ADD StatusBeforeCabinet nvarchar(32) NULL;

IF OBJECT_ID(N'dbo.MinisterSchedulingRequests', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.MinisterSchedulingRequests (
        Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_MinisterSchedulingRequests PRIMARY KEY,
        DiaryId int NOT NULL CONSTRAINT FK_MinisterSchedulingRequests_Diary REFERENCES dbo.diaries(Id),
        MinisterId int NOT NULL CONSTRAINT FK_MinisterSchedulingRequests_Minister REFERENCES dbo.users(Id),
        AssignedPaId int NOT NULL CONSTRAINT FK_MinisterSchedulingRequests_PA REFERENCES dbo.users(Id),
        MeetingWith nvarchar(200) NOT NULL,
        NoteForPa nvarchar(2000) NOT NULL,
        Status nvarchar(32) NOT NULL,
        ScheduledMeetingId int NULL CONSTRAINT FK_MinisterSchedulingRequests_Meeting REFERENCES dbo.meetings(Id),
        MeetingRequestId int NULL CONSTRAINT FK_MinisterSchedulingRequests_MeetingRequest REFERENCES dbo.meeting_requests(Id),
        CreatedAt datetime2 NOT NULL,
        CompletedAt datetime2 NULL
    );

    CREATE INDEX IX_MinisterSchedulingRequests_PaStatus
        ON dbo.MinisterSchedulingRequests(AssignedPaId, Status, CreatedAt);
    CREATE UNIQUE INDEX IX_MinisterSchedulingRequests_MeetingRequestId
        ON dbo.MinisterSchedulingRequests(MeetingRequestId) WHERE MeetingRequestId IS NOT NULL;
END;

COMMIT TRANSACTION;
