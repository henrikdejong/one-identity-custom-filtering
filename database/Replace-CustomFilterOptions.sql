-- Previews replacement options for an explicitly selected filter record.
-- Validates every clause with sample identities before committing the update.
-- Set @Apply = 1 only after reviewing the preview and setting @OriginalHash.
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @ExpectedDatabase sysname = NULL;
DECLARE @Uid varchar(38) = NULL;
DECLARE @OriginalHash varchar(64) = NULL;
DECLARE @Apply bit = 0;
IF @ExpectedDatabase IS NULL OR DB_NAME() <> @ExpectedDatabase
    THROW 50000, 'Set @ExpectedDatabase and connect to that database.', 1;
IF NULLIF(@Uid, '') IS NULL
    THROW 50008, 'Set @Uid to the filter record to update.', 1;
DECLARE @Options nvarchar(max) = N'[
  {
    "Clause": "UID_PersonWantsOrg IN (SELECT pwo.UID_PersonWantsOrg FROM PersonWantsOrg pwo WHERE pwo.UID_PersonOrdered = %UserID%)",
    "DisplayName": "Requests for me",
    "ParameterValue": "myRequests"
  },
  {
    "Clause": "UID_PersonWantsOrg IN (SELECT pwo.UID_PersonWantsOrg FROM PersonWantsOrg pwo WHERE pwo.UID_PersonInserted = %UserID%)",
    "DisplayName": "Requested by me",
    "ParameterValue": "requestedByMe"
  },
  {
    "Clause": "UID_PersonWantsOrg IN (SELECT pwo.UID_PersonWantsOrg FROM PersonWantsOrg pwo WHERE pwo.UID_PersonOrdered = %UserID% AND pwo.OrderState IN (SELECT state.OrderState FROM QER_VPWOOrderState state WHERE state.IsAssigned = 1))",
    "DisplayName": "My active products",
    "ParameterValue": "myProducts"
  },
  {
    "Clause": "UID_PersonWantsOrg IN (SELECT pwo.UID_PersonWantsOrg FROM PersonWantsOrg pwo INNER JOIN Person recipient ON recipient.UID_Person = pwo.UID_PersonOrdered WHERE recipient.UID_PersonHead = %UserID% AND recipient.UID_Person <> %UserID% AND pwo.OrderState IN (SELECT state.OrderState FROM QER_VPWOOrderState state WHERE state.IsAssigned = 1))",
    "DisplayName": "My direct team''s active products",
    "ParameterValue": "myTeamsProducts"
  },
  {
    "Clause": "UID_PersonWantsOrg IN (SELECT pwo.UID_PersonWantsOrg FROM PersonWantsOrg pwo WHERE (pwo.UID_PersonOrdered = %UserID% OR pwo.UID_PersonInserted = %UserID%) AND pwo.OrderState IN (SELECT state.OrderState FROM QER_VPWOOrderState state WHERE state.IsAssigned = 0 AND state.IsClosed = 0))",
    "DisplayName": "My pending requests",
    "ParameterValue": "myPendingRequests"
  },
  {
    "Clause": "UID_PersonWantsOrg IN (SELECT pwo.UID_PersonWantsOrg FROM PersonWantsOrg pwo WHERE pwo.UID_PersonOrdered = %UserID% AND pwo.OrderState IN (SELECT state.OrderState FROM QER_VPWOOrderState state WHERE state.IsAssigned = 1) AND pwo.ValidUntil > GETUTCDATE() AND pwo.ValidUntil <= DATEADD(day, 30, GETUTCDATE()))",
    "DisplayName": "My products expiring within 30 days",
    "ParameterValue": "myExpiringProducts"
  }
]
';
IF ISJSON(@Options) <> 1 THROW 50001, 'Invalid JSON options.', 1;

DECLARE @OptionsToTest TABLE (ParameterValue nvarchar(64) PRIMARY KEY, Clause nvarchar(max) NOT NULL);
INSERT @OptionsToTest (ParameterValue, Clause)
SELECT ParameterValue, Clause FROM OPENJSON(@Options)
WITH (ParameterValue nvarchar(64) '$.ParameterValue', Clause nvarchar(max) '$.Clause');
IF (SELECT COUNT(*) FROM @OptionsToTest) <> 6 THROW 50002, 'Expected six unique filter options.', 1;

DECLARE @TestUsers TABLE (Label varchar(30) PRIMARY KEY, UserId varchar(38) NOT NULL);
INSERT @TestUsers SELECT TOP (1) 'sample-recipient', UID_PersonOrdered
FROM dbo.PersonWantsOrg WHERE NULLIF(UID_PersonOrdered, '') IS NOT NULL ORDER BY UID_PersonOrdered;
INSERT @TestUsers SELECT TOP (1) 'sample-manager', recipient.UID_PersonHead
FROM dbo.PersonWantsOrg pwo JOIN dbo.Person recipient ON recipient.UID_Person=pwo.UID_PersonOrdered
WHERE NULLIF(recipient.UID_PersonHead, '') IS NOT NULL
GROUP BY recipient.UID_PersonHead ORDER BY COUNT_BIG(*) DESC, recipient.UID_PersonHead;
INSERT @TestUsers VALUES ('unknown-identity', '00000000-0000-0000-0000-000000000000');
IF EXISTS (SELECT 1 FROM dbo.Person WHERE UID_Person='00000000-0000-0000-0000-000000000000')
    THROW 50003, 'The negative-test identity unexpectedly exists.', 1;

DECLARE @Results TABLE (ParameterValue nvarchar(64), IdentityCase varchar(30), MatchingRequests bigint);
DECLARE @Parameter nvarchar(64), @Clause nvarchar(max), @Label varchar(30), @UserId varchar(38), @Sql nvarchar(max), @Matches bigint;
DECLARE Tests CURSOR LOCAL FAST_FORWARD FOR
    SELECT options.ParameterValue, options.Clause, users.Label, users.UserId
    FROM @OptionsToTest options CROSS JOIN @TestUsers users;
OPEN Tests;
FETCH NEXT FROM Tests INTO @Parameter, @Clause, @Label, @UserId;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @Sql = N'SELECT @Matches = COUNT_BIG(*) FROM dbo.PersonWantsOrg WHERE ' + REPLACE(@Clause, N'%UserID%', N'@UserId');
    EXEC sys.sp_executesql @Sql, N'@UserId varchar(38), @Matches bigint OUTPUT', @UserId=@UserId, @Matches=@Matches OUTPUT;
    IF @Label='unknown-identity' AND @Matches<>0 THROW 50004, 'A filter matched an unrelated identity.', 1;
    INSERT @Results VALUES (@Parameter, @Label, @Matches);
    FETCH NEXT FROM Tests INTO @Parameter, @Clause, @Label, @UserId;
END;
CLOSE Tests;
DEALLOCATE Tests;

BEGIN TRANSACTION;
DECLARE @Existing nvarchar(max);
SELECT @Existing=CCC_Options FROM dbo.CCC_CustomFilters WITH (UPDLOCK, HOLDLOCK)
WHERE UID_CCC_CustomFilters=@Uid AND CCC_EndPoint='itshop/requests' AND CCC_UrlParameter='custom_filter';
IF @Existing IS NULL THROW 50005, 'Expected filter record not found.', 1;
IF @Apply = 1 AND @Existing<>@Options
BEGIN
    IF @OriginalHash IS NULL OR CONVERT(varchar(64), HASHBYTES('SHA2_256', CONVERT(varbinary(max), @Existing)), 2)<>@OriginalHash
        THROW 50006, 'The existing options changed since inspection; update cancelled.', 1;
    UPDATE dbo.CCC_CustomFilters SET CCC_Options=@Options, XDateUpdated=GETUTCDATE()
    WHERE UID_CCC_CustomFilters=@Uid;
    IF @@ROWCOUNT<>1 THROW 50007, 'Expected exactly one updated record.', 1;
END;
COMMIT TRANSACTION;
SELECT @Apply AS Applied, @Options AS Proposed_CCC_Options,
    CONVERT(varchar(64), HASHBYTES('SHA2_256', CONVERT(varbinary(max), @Existing)), 2) AS ExpectedOriginalHash;
SELECT ParameterValue, IdentityCase, MatchingRequests FROM @Results ORDER BY ParameterValue, IdentityCase;
SELECT UID_CCC_CustomFilters, CCC_EndPoint, CCC_UrlParameter,
    (SELECT COUNT(*) FROM OPENJSON(CCC_Options)) AS OptionCount
FROM dbo.CCC_CustomFilters WHERE UID_CCC_CustomFilters=@Uid;
