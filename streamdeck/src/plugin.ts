import streamDeck from "@elgato/streamdeck";

import { SelectInput } from "./actions/select-input.js";

streamDeck.logger.setLevel("info");
streamDeck.actions.registerAction(new SelectInput());
streamDeck.connect();
