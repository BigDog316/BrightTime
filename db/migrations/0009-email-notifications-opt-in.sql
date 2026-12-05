-- =====================================================================
-- BrightTime :: migration 0009 :: notification email only when chosen (D190)
--
-- Notification emails start being sent, and email is now off until a person chooses it. Every
-- email setting stored so far was saved while nothing was sent (the settings screen sends every
-- choice, as shown, whenever it is saved), so none of them is anyone's choice: all are turned
-- off. The column's default stays true for the other channels; the application sets email's.
-- =====================================================================

update notify.preference set is_enabled = false where channel = 'email' and is_enabled;
