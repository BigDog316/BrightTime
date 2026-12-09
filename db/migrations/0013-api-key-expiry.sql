-- =====================================================================
-- BrightTime :: migration 0013 :: partners' API keys run out (D205)
--
-- platform.api_client.expires_on: the last day, in the county's time, a key works. Keys already
-- issued have none, and keep working as they did. And the notification kind that tells the
-- county's organisers a key runs out soon, or has.
-- =====================================================================

alter table platform.api_client add column expires_on date;

alter table notify.notification drop constraint ck_notification_kind;
alter table notify.notification add constraint ck_notification_kind check (notification_kind in
    ('deadline_reminder','session_reminder','saved_item_update','application_decision',
     'waitlist_offer','new_message','space_activity','badge_awarded','playlist_progress',
     'gig_match','gig_decision','moderation_outcome','consent_request','report_ready',
     'listing_approved','listing_changes_requested','clearance_expiring','work_reviewed',
     'showcase_request','curriculum_decision','curriculum_submitted',
     'training_expiring','hours_waiting','district_agreement','subject_request','security_incident','security_notice',
     'api_key_expiry','system'));
