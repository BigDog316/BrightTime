-- =====================================================================
-- BrightTime :: migration 0003 :: when a picture lost its owner, and its owners indexed (D181)
--
-- platform.media_object.unowned_since, which the nightly retention sweep stamps on media nothing
-- points at, and clears again if something does. Media is kept for the tenant's media period after
-- that. Existing media starts unstamped: the first sweep stamps what's unowned then, so nothing is
-- deleted until the tenant's media period (two years by default) after that.
--
-- And an index on every column with a foreign key to platform.media_object: the sweep looks each
-- picture up in all of them, and so does the key itself when a picture is deleted.
-- =====================================================================

alter table platform.media_object add column unowned_since timestamptz;
create index ix_media_object_unowned on platform.media_object (tenant_id, unowned_since) where unowned_since is not null;

create index ix_report_run_media_id on analytics.report_run (media_id) where media_id is not null;
create index ix_research_export_media_id on analytics.research_export (media_id) where media_id is not null;
create index ix_message_media_media_id on community.message_media (media_id);
create index ix_post_media_media_id on community.post_media (media_id);
create index ix_organisation_logo_media_id on directory.organisation (logo_media_id) where logo_media_id is not null;
create index ix_organisation_document_media_id on directory.organisation_document (media_id);
create index ix_waiver_signature_signature_media_id on enrollment.waiver_signature (signature_media_id) where signature_media_id is not null;
create index ix_parental_consent_evidence_media_id on identity.parental_consent (evidence_media_id) where evidence_media_id is not null;
create index ix_import_run_source_media_id on integration.import_run (source_media_id) where source_media_id is not null;
create index ix_asset_photo_media_id on landscape.asset_photo (media_id);
create index ix_field_observation_photo_media_id on landscape.field_observation (photo_media_id) where photo_media_id is not null;
create index ix_badge_class_image_media_id on learning.badge_class (image_media_id) where image_media_id is not null;
create index ix_issuer_profile_image_media_id on learning.issuer_profile (image_media_id) where image_media_id is not null;
create index ix_learner_profile_avatar_media_id on learning.learner_profile (avatar_media_id) where avatar_media_id is not null;
create index ix_playlist_hero_media_id on learning.playlist (hero_media_id) where hero_media_id is not null;
create index ix_portfolio_export_media_id on learning.portfolio_export (media_id) where media_id is not null;
create index ix_project_media_media_id on learning.project_media (media_id);
create index ix_collection_hero_media_id on opportunity.collection (hero_media_id) where hero_media_id is not null;
create index ix_listing_hero_media_id on opportunity.listing (hero_media_id) where hero_media_id is not null;
create index ix_listing_media_media_id on opportunity.listing_media (media_id);
create index ix_neighbourhood_page_hero_media_id on opportunity.neighbourhood_page (hero_media_id) where hero_media_id is not null;
create index ix_course_enrollment_certificate_media_id on workforce.course_enrollment (certificate_media_id) where certificate_media_id is not null;
create index ix_course_unit_media_id on workforce.course_unit (media_id) where media_id is not null;
create index ix_curriculum_resource_media_id on workforce.curriculum_resource (media_id) where media_id is not null;
create index ix_mentor_profile_avatar_media_id on workforce.mentor_profile (avatar_media_id) where avatar_media_id is not null;
