-- =====================================================================
-- BrightTime :: migration 0008 :: finding a text by the provider's id (D188)
--
-- notify.delivery by (provider, provider_ref): Twilio reports what became of a text by its own
-- message id, so the status callback finds the delivery by it.
-- =====================================================================

create index ix_delivery_provider_ref on notify.delivery (provider, provider_ref) where provider_ref is not null;
