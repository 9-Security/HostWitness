# Built-in Sigma rules

The `.yml` files in this folder are detection rules from the [SigmaHQ](https://github.com/SigmaHQ/sigma)
project, copied unmodified. They are licensed under the **Detection Rule License (DRL) 1.1**
([LICENSE.Detection.Rules.md](LICENSE.Detection.Rules.md), <https://github.com/SigmaHQ/Detection-Rule-License>),
not under HostWitness's Apache-2.0 license. Each rule's `author` field identifies its authors; HostWitness
keeps that attribution in every detection it reports (`RuleAuthor`) together with a link to the rule (`RuleUrl`).

`ruleset.json` records the SigmaHQ release and commit and the selection criteria. Regenerate the folder with
`python scripts/update-sigma-rules.py <SigmaHQ checkout>`; do not edit rules here by hand.
