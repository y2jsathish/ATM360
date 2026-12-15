/*
  Phase 17H: default alert rules for the Vynamic View watcher.
  The agent raises ConditionRaised / ConditionCleared with Attributes.condition = 'VynamicViewDown' (service not running, process missing or health check failing for two samples in a row)
  and 'VynamicViewIncompatible' (file version outside the range the site has tested). Severities are a starting point.
  Re-runnable: a rule is added only if its AlertType is missing. Not executed against SQL Server from the cloud build that wrote it.
*/
SET NOCOUNT ON;
GO
:on error exit
USE [$(DatabaseName)];
GO
;WITH r (Name, Condition, AlertType, Title, BaseSeverity, ResolveHold, Description) AS
(
    SELECT * FROM (VALUES
     (N'Vynamic View down',         'VynamicViewDown',         'VynamicViewDown',         N'Vynamic View is not healthy',                 4, 120, N'The Vynamic View service or process is not running, or its local health check is failing.'),
     (N'Vynamic View incompatible', 'VynamicViewIncompatible', 'VynamicViewIncompatible', N'Vynamic View version is outside the tested range', 3, 600, N'The installed Vynamic View version is older or newer than the range configured for this site.')
    ) v (a, b, c, d, e, f, g)
)
INSERT alr.AlertRules (Name, EventType, Condition, AlertType, Title, BaseSeverity, Scope, ClearEventType, ResolveHoldSeconds, Description)
SELECT r.Name, 'ConditionRaised', r.Condition, r.AlertType, r.Title, r.BaseSeverity, 'Atm', 'ConditionCleared', r.ResolveHold, r.Description
FROM r
WHERE NOT EXISTS (SELECT 1 FROM alr.AlertRules x WHERE x.AlertType = r.AlertType);
GO
