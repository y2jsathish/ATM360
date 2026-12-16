/*
  Phase 17E: default alert rule for self-healing escalations.
  The agent raises ConditionRaised / ConditionCleared with Attributes.condition = 'SelfHealingEscalated' when an automatic recovery did not work or was not permitted,
  and a person has to act. The detail says which scenario and why. Informational 'SelfHealingAction' conditions are stored as events and have no alert rule on purpose.
  Re-runnable: the rule is added only if its AlertType is missing. Not executed against SQL Server from the cloud build that wrote it.
*/
SET NOCOUNT ON;
GO
:on error exit
USE [$(DatabaseName)];
GO
IF NOT EXISTS (SELECT 1 FROM alr.AlertRules WHERE AlertType = 'SelfHealingEscalated')
    INSERT alr.AlertRules (Name, EventType, Condition, AlertType, Title, BaseSeverity, Scope, ClearEventType, ResolveHoldSeconds, Description)
    VALUES (N'Self-healing escalated', 'ConditionRaised', 'SelfHealingEscalated', 'SelfHealingEscalated',
            N'Automatic recovery did not fix a problem', 3, 'Atm', 'ConditionCleared', 300,
            N'The agent tried, or was not allowed, to recover automatically and needs a person. See the detail for the scenario.');
GO
