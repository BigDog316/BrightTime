-- =====================================================================
-- BrightTime :: migration 0014 :: a partner's contact told their key runs out (D206)
--
-- platform.api_client.contact_warned_for and contact_lapsed_for: the last day the key's contact
-- was emailed of, warned it was coming and told it had passed, so the night's sweep tells them
-- once for each day.
-- =====================================================================

alter table platform.api_client add column contact_warned_for date;
alter table platform.api_client add column contact_lapsed_for date;
