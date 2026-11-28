-- Requires plugin version 1.0.0 or newer. Deploy the DLL before applying this change.
-- Choose OR (at least one selected option) or AND (all selected options).
-- This preserves all existing options. No schema or permission changes.
-- Preview by default; set @Apply = 1 to save the proposed configuration.
SET NOCOUNT ON;
SET XACT_ABORT ON;

-- Set these explicitly for your environment before running even the preview.
DECLARE @ExpectedDatabase sysname = NULL;
DECLARE @Uid varchar(38) = NULL;
DECLARE @Apply bit = 0;
DECLARE @Operator nvarchar(10) = N'OR';
IF @ExpectedDatabase IS NULL OR DB_NAME() <> @ExpectedDatabase
    THROW 50000, 'Set @ExpectedDatabase and connect to that database.', 1;
IF NULLIF(@Uid, '') IS NULL
    THROW 50006, 'Set @Uid to the filter record to update.', 1;
SET @Operator = UPPER(LTRIM(RTRIM(@Operator)));
IF @Operator IS NULL OR @Operator NOT IN (N'OR', N'AND')
    THROW 50001, 'Operator must be OR or AND.', 1;

BEGIN TRY
    BEGIN TRANSACTION;
    DECLARE @Existing nvarchar(max), @Options nvarchar(max), @Updated nvarchar(max);
    SELECT @Existing = CCC_Options FROM dbo.CCC_CustomFilters WITH (UPDLOCK, HOLDLOCK)
    WHERE UID_CCC_CustomFilters = @Uid
      AND (XMarkedForDeletion = 0 OR XMarkedForDeletion IS NULL);
    IF @Existing IS NULL THROW 50002, 'Active filter record not found.', 1;
    IF ISJSON(@Existing) <> 1 THROW 50003, 'Existing CCC_Options is not valid JSON.', 1;

    -- JSON_QUERY normalizes leading whitespace before testing the root kind.
    SET @Options = JSON_QUERY(@Existing);
    IF LEFT(LTRIM(REPLACE(REPLACE(REPLACE(@Options, CHAR(9), ''), CHAR(10), ''), CHAR(13), '')), 1) = '['
        SET @Updated = JSON_MODIFY(JSON_MODIFY(N'{}', '$.Operator', @Operator), '$.Options', JSON_QUERY(@Options));
    ELSE
    BEGIN
        SET @Options = JSON_QUERY(@Existing, '$.Options');
        IF @Options IS NULL OR LEFT(LTRIM(REPLACE(REPLACE(REPLACE(@Options, CHAR(9), ''), CHAR(10), ''), CHAR(13), '')), 1) <> '['
            THROW 50004, 'Options must be an array.', 1;
        SET @Updated = JSON_MODIFY(@Existing, '$.Operator', @Operator);
    END;

    IF @Apply = 1 AND @Updated <> @Existing
    BEGIN
        UPDATE dbo.CCC_CustomFilters SET CCC_Options = @Updated, XDateUpdated = GETUTCDATE()
        WHERE UID_CCC_CustomFilters = @Uid;
        IF @@ROWCOUNT <> 1 THROW 50005, 'Expected one updated record.', 1;
    END;
    COMMIT TRANSACTION;

    SELECT @Uid AS UID_CCC_CustomFilters, @Apply AS Applied, @Operator AS Operator,
        (SELECT COUNT(*) FROM OPENJSON(@Updated, '$.Options')) AS OptionCount,
        @Updated AS Proposed_CCC_Options;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
