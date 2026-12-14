// World commands of the test agent: read and change what must be the same in both games, and who is wanted for what.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace SodCoop
{
    internal static partial class Net
    {
        static NewAddress GtAddress(string id) { return CityData.Instance.addressDictionary[int.Parse(id)]; }

        static int GtFlags(Interactable i)
        {
            return (i.sw0 ? 1 : 0) | (i.sw1 ? 2 : 0) | (i.sw2 ? 4 : 0) | (i.sw3 ? 8 : 0) | (i.locked ? 16 : 0) | (i.rem ? 32 : 0) | (i.inInventory != null ? 64 : 0);
        }

        static object GtWorld(string[] a)
        {
            var cd = CityData.Instance; var me = Player.Instance; var gc = GameplayController.Instance;
            switch (a[0])
            {
                // ---- items
                case "near": // near preset [n]: not taken, not held, part of the city
                {
                    var p = me.transform.position; var l = new List<Interactable>();
                    foreach (var i in cd.interactableDirectory)
                        if (i != null && i.id > 0 && i.id < RuntimeIdStart && !i.rem && i.inInventory == null && PresetNameOf(i) == a[1]) l.Add(i);
                    return l.OrderBy(x => (x.wPos - p).sqrMagnitude).Take(a.Length > 2 ? int.Parse(a[2]) : 5).Select(GtItem).ToArray();
                }
                case "firstitem": foreach (var i in cd.interactableDirectory) if (i != null && PresetNameOf(i) == a[1]) return i.id; return null;
                case "flags": { var i = FindById(int.Parse(a[1])); return i == null ? null : Obj("flags", GtFlags(i), "taken", i.rem, "val", i.val); }
                case "use": // use id action: as if the player pressed the key
                {
                    var it = FindById(int.Parse(a[1]));
                    foreach (var x in it.preset.GetActions(0)) if (x.interactionName == a[2]) { it.OnInteraction(x, me, false, 0f); return true; }
                    return false;
                }
                case "setval": FindById(int.Parse(a[1])).SetValue(F(a[2])); return null;
                case "switch": FindById(int.Parse(a[1])).SetSwitchState(a[2] == "1", null, false, true, false); return null;
                case "delete": FindById(int.Parse(a[1])).SafeDelete(false); return null;

                // ---- the player
                case "knockout": me.TriggerPlayerKO(Vector3.forward, 0f, false); return null;
                case "dialog":
                {
                    var ic = InteractionController.Instance;
                    return Obj("open", ic.dialogMode, "with", ic.talkingTo != null ? PresetNameOf(ic.talkingTo) : "", "inBed", ic.lockedInInteraction != null, "ko", me.playerKOInProgress, "downed", downed);
                }

                // ---- crime
                case "crimes":
                {
                    var fines = new List<string>(); foreach (var f in StatusController.Instance.activeFineRecords) fines.Add(f.addressID + ":" + f.crime + ":" + (f.confirmed ? "confirmed" : "open"));
                    var wanted = new List<int>(); foreach (var b in CityBuildings.Instance.buildingDirectory) if (b != null && b.wantedInBuilding > SessionData.Instance.gameTime) wanted.Add(b.buildingID);
                    int see = 0, seeOther = 0, chase = 0, chaseOther = 0;
                    foreach (var h in cd.citizenDirectory)
                    {
                        if (h == null) continue;
                        if (h.seesIllegal != null) foreach (var k in h.seesIllegal) { if (k.Key == null) continue; if (k.Key.isPlayer) see++; else if (IsPuppetActor(k.Key)) seeOther++; }
                        var t = h.ai != null ? h.ai.persuitTarget : null; if (t == null) continue;
                        if (t.isPlayer) chase++; else if (IsPuppetActor(t)) chaseOther++;
                    }
                    return Obj("fines", fines, "wanted", wanted, "passes", gc.guestPasses.Count, "illegal", me.illegalStatus, "trespassing", me.isTrespassing,
                        "chasedBy", me.persuedBy.Count, "witnesses", me.witnessesToIllegalActivity.Count,
                        "npcsSeeMe", see, "npcsSeeOther", seeOther, "npcsChaseMe", chase, "npcsChaseOther", chaseOther);
                }
                case "illegal": InteractionController.Instance.SetIllegalActionActive(a[1] == "1"); return null;
                case "record": return new[] { profiles.Values.Sum(x => x.fines.Count), profiles.Values.Sum(x => x.wanted.Count), profiles.Values.Sum(x => x.passes.Count) }; // host: what it keeps for the clients
                case "clearrecord": RestoreCrime(me, null); return null;
                case "stand": // stand x y z: exactly there, "tp" only knows the middle of a tile
                    me.charController.enabled = false; me.transform.position = new Vector3(F(a[1]), F(a[2]), F(a[3])); me.charController.enabled = true; return null;
                case "look": // look x y z: turns the head there
                {
                    var r = Quaternion.LookRotation(new Vector3(F(a[1]), F(a[2]), F(a[3])) - me.cam.transform.position).eulerAngles;
                    me.transform.rotation = Quaternion.Euler(0f, r.y, 0f); me.cam.transform.localRotation = Quaternion.Euler(r.x, 0f, 0f);
                    me.fps.InitialiseController(true, true);
                    return null;
                }
                case "looking": { var ic = InteractionController.Instance; var t = ic.currentLookAtTransform; var who = t != null ? t.GetComponentInParent<Citizen>() : null; return Obj("at", who != null && IsPuppetId(who.humanID) ? "other player" : t != null ? t.name : "", "thing", ic.currentLookingAtInteractable != null, "cursor", ic.displayingInteraction); }
                case "chasers": // citizen: target, why
                {
                    var l = new List<string>(); string Who(Actor t) { return t == null ? "-" : t.isPlayer ? "me" : IsPuppetActor(t) ? "other" : t.name; }
                    foreach (var h in cd.citizenDirectory)
                    {
                        var ai = h != null ? h.ai : null; if (ai == null) continue;
                        bool byMe = me.persuedBy.Contains(h);
                        if (byMe || ai.persuit || ai.inCombat) l.Add($"{h.humanID} {h.citizenName}: chase {ai.persuit} {Who(ai.persuitTarget)}, fight {ai.inCombat} {Who(ai.attackTarget)}, in my list {byMe}, sees {(h.seesIllegal.Count)}, at {h.currentGameLocation?.name}");
                    }
                    return l;
                }
                case "heal": me.ResetHealthToMaximum(); return null;
                case "reset": // nothing left over from the test before: on its feet, healthy, no record, no alarms
                    if (downed) GetUp(me, MyPid);
                    me.ResetHealthToMaximum(); RestoreCrime(me, null);
                    if (IsHost)
                    {
                        foreach (var b in CityBuildings.Instance.buildingDirectory) if (b != null && b.alarmActive) b.SetAlarm(false, null, null);
                        foreach (var x in AlarmAddresses()) if (x.a.alarmActive) x.a.SetAlarm(false, null);
                    }
                    return !me.playerKOInProgress;
                case "fine": StatusController.Instance.AddFineRecord(GtAddress(a[1]), null, StatusController.CrimeType.trespassing, true, -1, false); return null;
                case "wanted": StatusController.Instance.SetWantedInBuilding(GtAddress(a[1]).building, 5f); return null;
                case "alarm": GtAddress(a[1]).building.SetAlarm(a[2] != "off", a[2] == "me" ? me : a[2] == "other" ? PuppetOf(players[0]) : null, null); return null;
                case "alarms":
                {
                    var b = GtAddress(a[1]).building; var t = new List<string>();
                    foreach (var h in b.alarmTargets) if (h != null) t.Add(h.isPlayer ? "me" : IsPuppetActor(h) ? "other" : h.humanID.ToString());
                    return Obj("on", b.alarmActive, "mode", b.targetMode.ToString(), "targets", t);
                }
                case "alarmmode":
                {
                    var b = GtAddress(a[1]).building; if (a.Length > 2) b.SetTargetMode((NewBuilding.AlarmTargetMode)int.Parse(a[2]), true);
                    return (int)b.targetMode;
                }
                case "breakable": // nearest thing that can break and is in the scene now
                {
                    var p = me.transform.position;
                    return cd.interactableDirectory.ToArray().Where(i => i != null && i.controller != null && !i.rem && i.inInventory == null && i.preset != null && i.preset.breakable && i.preset.particleProfile != null)
                        .OrderBy(i => (i.wPos - p).sqrMagnitude).Take(5).Select(GtItem).ToArray();
                }
                case "break": { var ic = FindById(int.Parse(a[1])).controller; if (ic == null) return false; ic.BreakObject(ic.transform.position, Vector3.up, 10f, null); return true; }
                case "homes": // awake citizens who are at home: humanID, address, position
                {
                    var l = new List<object>();
                    foreach (var c in cd.citizenDirectory)
                    {
                        if (c == null || c.isPlayer || c.isDead || IsPuppetId(c.humanID) || c.isAsleep || c.home == null || c.currentGameLocation == null) continue;
                        var at = c.currentGameLocation.thisAsAddress; if (at == null || at.id != c.home.id || l.Any(x => (int)((Dictionary<string, object>)x)["address"] == at.id)) continue;
                        l.Add(Obj("id", c.humanID, "address", at.id, "building", at.building.buildingID, "pos", Arr(c.transform.position)));
                    }
                    return l;
                }

                // ---- side jobs, murder cases, dialogs
                case "jobs": // [all]: id, kind, state, taken, phase; ended ones only with "all"
                {
                    var l = new List<string>();
                    foreach (var kv in SideJobController.Instance.allJobsDictionary) { var j = kv.Value; if (j != null && (a.Length > 1 || j.state != SideJob.JobState.ended)) l.Add($"{j.jobID} {j.presetStr} {j.state} taken={j.accepted} phase={j.phase}"); }
                    return l;
                }
                case "job": return GtJob(JobById(int.Parse(a[1])));
                case "jobtake": JobById(int.Parse(a[1])).AcceptJob(); return null;
                case "jobinfo": { var j = JobById(int.Parse(a[1])); j.OnAcquireJobInfo(j.jobInfoDialogMsg ?? ""); return j.knowHandInLocation; }
                case "pause": SessionData.Instance.PauseGame(false); return SessionData.Instance.play; // "resume" ends it
                case "caseshow": CasePanelController.Instance.SetActiveCase(GtFindCase(a[1])); return null;
                case "casenew": return CasePanelController.Instance.CreateNewCase(Case.CaseType.custom, Case.CaseStatus.closable, true, a[1]) != null;
                case "caseanswer": GtAnswer(GtFindCase(a[1])); return GtCase(GtFindCase(a[1])); // fills in the right answers
                case "jobfail": JobById(int.Parse(a[1])).TriggerFail("test"); return null;
                case "cases": { var l = new List<object>(); foreach (var c in CasePanelController.Instance.activeCases) l.Add(GtCase(c)); return l; }
                case "caseform": GtFindCase(a[1]).SetStatus(Case.CaseStatus.handInCollected, false); return null; // case: job id or "murder"
                case "casesubmit": // case: hands it in with the right answers, like the box in City Hall
                {
                    var c = GtFindCase(a[1]); if (a.Length < 3) GtAnswer(c); // "wrong": as it is
                    c.SetStatus(Case.CaseStatus.submitted, false); return GtCase(c);
                }
                case "caseclose": // case: with the button on the options page of its form; "popup n" then answers the question
                    CasePanelController.Instance.SetActiveCase(GtFindCase(a[1])); CasePanelController.Instance.CloseCaseButton();
                    foreach (var o in Resources.FindObjectsOfTypeAll<ResolveOptionsController>()) if (o.wcc != null) { o.CloseCaseButton(); return PopupMessageController.Instance.active; }
                    throw new Exception("the form has no options page");
                case "popup": PopupMessageController.Instance.OnButtonPress(int.Parse(a[1])); return PopupMessageController.Instance.active;
                case "murders": return AllMurders().Select(x => $"{x.m.murderID} {x.m.state} active={x.active} victim={x.m.victimID} dead={x.m.victim?.isDead} murderer={x.m.murdererID} at={x.m.location?.name} time={x.m.killTime:F2} weapon={(x.m.weapon != null ? PresetNameOf(x.m.weapon) : "-")}").ToArray();
                case "kill": // a new murder happens now at the home of the victim
                {
                    var mc = MurderController.Instance; var last = AllMurders().OrderBy(x => x.m.murderID).Last().m;
                    var killer = mc.currentMurderer ?? last.murderer; Human victim = null;
                    foreach (var h in cd.citizenDirectory) if (h != null && !h.isPlayer && !IsPuppetId(h.humanID) && !h.isDead && h != killer && h.home != null && h.currentGameLocation != null && h.currentGameLocation == h.home) { victim = h; break; }
                    var m = mc.ExecuteNewMurder(killer, victim, last.preset, last.mo, victim.home);
                    m.SetMurderLocation(victim.home); m.weapon = last.weapon;
                    m.SetMurderState(MurderController.MurderState.executing, true, false);
                    victim.ai.SetKO(true, Vector3.zero, Vector3.zero, true, 0f); // a deadly blow does both at once
                    victim.Murder(killer, true, m, last.weapon, 0f);
                    m.SetMurderState(MurderController.MurderState.post, true, true);
                    return Obj("murder", m.murderID, "victim", victim.humanID, "address", victim.home.id, "pos", Arr(victim.transform.position));
                }
                case "weapon": // weapon preset: the killer of the newest murder gets a new weapon, like after buying one
                {
                    var m = AllMurders().OrderBy(x => x.m.murderID).Last().m; var k = m.murderer;
                    var it = InteractableCreator.Instance.CreateWorldInteractable(FindPreset(a[1]), k, null, null, k.transform.position, Vector3.zero, null, null, "");
                    it.SetInInventory(k); m.weapon = it; m.weaponID = it.id; return GtItem(it);
                }
                case "murdersend": murderSentSig.Clear(); return null; // host: the murders go out once more, as after any change
                case "sharedwith": { int n = 0; foreach (var i in cd.interactableDirectory) if (i != null && GidOf(i) == int.Parse(a[1])) n++; return n; } // how many items here have that shared number
                case "shove": foreach (var i in a[4].Split(',')) FindById(int.Parse(i)).ForcePhysicsActive(false, true, new Vector3(F(a[1]), F(a[2]), F(a[3])), ForceMode.VelocityChange, false); return null; // x y z item[,item]: hit by something
                case "lies": { var i = FindById(int.Parse(a[1])); return i.controller == null || i.controller.physicsOn ? null : Arr(i.controller.transform.position); } // item: where it is seen, nothing while it moves
                // the board of the first shared case; every command returns what is on it: id, crossed out, text, number of strings of one's own
                case "pin": case "note": case "write": case "cross": case "unpin": case "board":
                {
                    var c = SharedCases()[0].c; var cp = CasePanelController.Instance; var dk = new Il2CppSystem.Collections.Generic.List<Evidence.DataKey>(); dk.Add(Evidence.DataKey.name);
                    if (a[0] == "pin") cp.PinToCasePanel(c, EvidenceById(a[1]), dk, true, Vector2.zero, false); // evidence
                    else if (a[0] == "note") // text [evidence it hangs on], the way the game does it
                    {
                        var ev = EvidenceCreator.Instance.CreateEvidence("PlayerStickyNote", NotePrefix + InterfaceController.assignStickyNoteID++, null, null, null, null, null, true, null);
                        ev.SetNote(dk, a[1]);
                        if (a.Length > 2) { var from = new Il2CppSystem.Collections.Generic.List<Evidence>(); from.Add(EvidenceById(a[2])); EvidenceCreator.Instance.CreateFact("CustomLink", null, ev, from, null, false, null, dk, dk, true); }
                        cp.PinToCasePanel(c, ev, dk, true, Vector2.zero, false);
                    }
                    else if (a[0] == "write") EvidenceById(a[1]).SetNote(dk, a[2]); // evidence text
                    else if (a[0] != "board") foreach (var el in c.caseElements) if (el.id == a[1])
                    {
                        if (a[0] == "unpin") cp.UnPinFromCasePanel(c, EvidenceById(a[1]), el.dk, false, el);
                        else if (el.pinnedController != null) el.pinnedController.ToggleCrossedOut(); else el.co = !el.co;
                        break;
                    }
                    var l = new List<object>();
                    foreach (var el in c.caseElements) { int strings = 0; foreach (var f in EvidenceById(el.id).allFacts) if (f.fact != null && f.fact.isCustom) strings++; l.Add(new object[] { el.id, el.co, NoteText(el.id), strings }); }
                    return l;
                }
                case "strikedead": { var h = GtHuman(a[1]); h.ai.SetKO(true, Vector3.zero, Vector3.zero, true, 0f); h.isDead = true; return null; } // simulation: what is left of a murder there
                case "body": { var l = new List<object>(); foreach (var rb in GtHuman(a[1]).animationController.createdRBs) if (rb != null) l.Add(Arr(rb.position)); return l; } // citizen: where the parts of the body lie
                case "victimfound": MurderController.Instance.OnVictimDiscovery(); return null;
                case "citizen": { var h = GtHuman(a[1]); return Obj("name", h.citizenName, "evidence", h.evidenceEntry.evID, "dead", h.isDead, "ko", h.ai != null && h.ai.ko, "restrained", h.ai != null && h.ai.restrained, "pos", Arr(h.transform.position), "talking", h.interactingWith != null ? PresetNameOf(h.interactingWith) : "", "known", string.Join(",", h.evidenceEntry.GetTiedKeys(Evidence.DataKey.photo).ToArray()), "options", GtOptions(h), "home", h.home != null ? h.home.id : 0); }
                case "talk": { var h = GtHuman(a[1]); ActionController.Instance.TalkTo(h.interactable, me.currentNode, me); return InteractionController.Instance.dialogMode; }
                case "talkend": InteractionController.Instance.SetDialog(false, null); return null;
                case "said": { var l = new List<string>(); foreach (var b in InteractionController.Instance.dialogOptions) l.Add((b.selectable ? "" : "- ") + b.option.preset.name + (b.option.jobRef != null ? " job " + b.option.jobRef.jobID : "")); return l; } // choices on screen
                case "say": // say citizen preset [success|fail] [job]: chooses that line
                {
                    var h = GtHuman(a[1]);
                    foreach (var kv in h.evidenceEntry.TryCast<EvidenceWitness>().dialogOptions) foreach (var o in kv.Value)
                        if (o.preset.name == a[2] && (a.Length < 5 || o.jobRef != null && o.jobRef.jobID.ToString() == a[4])) return DialogController.Instance.ExecuteDialog(o, h.interactable, me.currentNode, me, a.Length > 3 ? Enum.Parse<DialogController.ForceSuccess>(a[3]) : DialogController.ForceSuccess.none);
                    throw new Exception(h.citizenName + " has no line " + a[2]);
                }

                // ---- places
                case "place": { var x = GtAddress(a[1]); return Obj("crimeScene", x.isCrimeScene, "pass", gc.guestPasses.TryGetValue(x, out var gp) ? PassEnd(gp.x, gp.y) : 0f, "password", gc.playerKnowsPasswords.Contains(x.id), "police", gc.enforcerCalls.ContainsKey(x)); }
                case "crimescene": GtAddress(a[1]).SetAsCrimeScene(a[2] == "1"); return null;
                case "police": gc.CallEnforcers(GtAddress(a[1]), false, false, 0f); return null;
                case "pass": gc.AddGuestPass(GtAddress(a[1]), a.Length > 2 ? F(a[2]) : 5f); return null; // pass address [hours]: "place" says until when
                case "myroom": return me.currentRoom.roomID;
                case "room": { var r = cd.roomDictionary[int.Parse(a[1])]; return Obj("light", r.mainLightStatus, "gas", r.gasLevel, "steam", r.steamOn); }
                case "light": cd.roomDictionary[int.Parse(a[1])].SetMainLights(a[2] == "1", "test", null, false, false); return null;
                case "gas": cd.roomDictionary[int.Parse(a[1])].AddGas(F(a[2])); return null;
                case "steam": cd.roomDictionary[int.Parse(a[1])].SetSteam(a[2] == "1"); return null;
                case "dump": return GtDump(a[1]);
                // ---- what citizens leave behind (Net.Traces.cs)
                case "memory": { var d = new Dictionary<string, float>(); foreach (var kv in GtHuman(a[1]).lastSightings) if (kv.Key != null) d[kv.Key.humanID.ToString()] = kv.Value.time; return d; } // citizen: whom they saw and when
                case "stab": // citizen: a real wound with blood, not deadly
                {
                    var sp = Resources.FindObjectsOfTypeAll<SpatterPatternPreset>()[0]; var h = GtHuman(a[1]);
                    MurderWeaponPreset? knife = null; foreach (var x in Resources.FindObjectsOfTypeAll<MurderWeaponPreset>()) if (x.entryWound != null && x.bloodPoolAmount > 0f) { knife = x; break; }
                    h.TryCast<Citizen>().CreateWoundClosestToPoint(h.transform.position + Vector3.up * 1.2f, h.transform.forward, knife!.entryWound, knife);
                    h.RecieveDamage(0.05f, me, h.transform.position + Vector3.up * 1.2f, h.transform.forward, sp, sp, SpatterSimulation.EraseMode.neverOrManual, false, false, 0f, 1f, false, true, 1f);
                    return h.currentWounds.Count;
                }
                case "wounds": { var l = new List<string>(); foreach (var x in GtHuman(a[1]).currentWounds) { var pool = x.bloodPoolID > 0 ? FindById(x.bloodPoolID) : null; l.Add($"{x.timestamp:F3} {x.closestLocal} pool {(pool != null ? GidOf(pool) : 0)}"); } return l; }
                case "blood": { var at = me.transform.position + Vector3.up * 1.3f; new SpatterSimulation(at, me.transform.position + Vector3.forward, Resources.FindObjectsOfTypeAll<SpatterPatternPreset>()[0], SpatterSimulation.EraseMode.neverOrManual); return at.y; } // where: its height
                case "citylitter": { var l = new List<string>(); foreach (var it in cd.interactableDirectory) if (it != null && it.id > 0 && it.id < RuntimeIdStart && it.mtr > 0f) l.Add($"{it.id} {PresetNameOf(it)} {it.mtr:F2} changed={dirtyItems.Contains(it.id)}"); return l; } // things of the city that became litter
                case "stains": { int n = 0; foreach (var s in gc.spatter) if (s != null && s.eraseMode != SpatterSimulation.EraseMode.quickDespawn) n++; return n; } // without the drops behind a bleeding player, gone in seconds
                case "bloodat": { int n = 0; foreach (var s in gc.spatter) if (s != null && Mathf.Abs(s.worldOrigin.y - float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture)) < 0.001f) n++; return n; } // height: how many there
                case "explore": { var r = cd.roomDictionary[int.Parse(a[1])]; if (a.Length > 2) r.SetExplorationLevel(int.Parse(a[2])); return r.explorationLevel; } // room [level]
                case "unexplored": { var l = new List<int>(); foreach (var kv in cd.roomDictionary) if (kv.Value != null && kv.Value.roomID == kv.Key && kv.Value.explorationLevel == 0) l.Add(kv.Key); return l; }
                case "vents": foreach (var v in cd.airVentDirectory) if (v != null && v.ventID == int.Parse(a[1])) { if (a.Length > 2) v.SetDiscovered(true); return v.discovered; } return null; // vent [on]
                case "ducts": { int n = 0; bool more = a.Length > 1; foreach (var g in cd.airDuctGroupDirectory) foreach (var d in g.airDucts) { if (more && !d.discovered && g.airDucts.Count > 5) { d.SetDiscovered(true); more = false; } if (d.discovered) n++; } return n; } // [more]: how many are on the map
                case "prison": { var h = GtHuman(a[1]); if (a.Length > 2) h.RemoveFromWorld(a[2] == "1"); return h.removedFromWorld; } // citizen [0|1]
                case "progress": // [add]: perks, books read and hotel rooms of this player
                {
                    if (a.Length > 1) { gc.booksRead.Add("book of " + MyPid); gc.socialCreditPerks.Add(SocialControls.Instance.socialCreditBuffs[IsHost ? 0 : 1]); gc.hotelGuests.Add(new GameplayController.HotelGuest { humanID = 1, addID = me.home != null ? me.home.id : 1, roomCost = 100 + MyPid, lastPayment = SessionData.Instance.gameTime, nextPayment = SessionData.Instance.gameTime + 24f }); }
                    var l = new List<string>(); foreach (var b in gc.booksRead) l.Add(b); foreach (var b in gc.socialCreditPerks) l.Add(b.name); foreach (var g in gc.hotelGuests) if (g.humanID == 1) l.Add("hotel " + g.roomCost);
                    return l;
                }
                case "save": SaveStateController.Instance.CaptureSaveStateAsync(a[1], true); return null; // written in the background as <name>.sodb, then "savejson" can read it
                case "savejson": // savejson from.sodb to.json: the save as plain text; returns the items whose shared number is another one than here
                {
                    using (var from = new System.IO.Compression.BrotliStream(File.OpenRead(a[1]), System.IO.Compression.CompressionMode.Decompress)) using (var to = File.Create(a[2])) from.CopyTo(to);
                    var d = new Dictionary<string, int>(); foreach (var i in cd.interactableDirectory) if (i != null && GidOf(i) != i.id) d[i.id.ToString()] = GidOf(i);
                    return d;
                }
                case "menurows": // menurows [row shown]: heights of the main menu's buttons, top to bottom; shows or hides a row first and ends the animation of our buttons
                {
                    var panel = (Transform)GtEval("UiKit.mainPanel");
                    if (a.Length > 1)
                    {
                        panel.Find(a[1]).gameObject.SetActive(a[2] == "1"); Canvas.ForceUpdateCanvases();
                        foreach (var b in new[] { "mpBtn", "chBtn" }) { var j = ((GameObject)GtEval("UiKit." + b)).GetComponent<JuiceController>(); j.enabled = true; j.enabled = false; }
                    }
                    var l = new List<float>();
                    for (int i = 0; i < panel.childCount; i++) { var c = panel.GetChild(i); if (c.gameObject.activeSelf && c.GetComponent<ButtonController>() != null) l.Add(c.localPosition.y); }
                    return l;
                }
                case "state-dump": DumpState("test"); return DumpPath; // what F10 does
            }
            throw new ArgumentException("unknown command " + a[0]);
        }

        static Human GtHuman(string id) { Human h; if (!CityData.Instance.GetHuman(int.Parse(id), out h, false)) throw new Exception("no citizen " + id); return h; }

        static List<string> GtOptions(Human h)
        {
            var l = new SortedSet<string>(); var w = h.evidenceEntry.TryCast<EvidenceWitness>();
            foreach (var kv in w.dialogOptions) foreach (var o in kv.Value) l.Add(kv.Key + ":" + o.preset.name + (o.jobRef != null ? " job " + o.jobRef.jobID : ""));
            return l.ToList();
        }

        static Case GtFindCase(string a)
        {
            return FindCase(a == "murder" ? -1 : int.Parse(a)) ?? throw new Exception("no case " + a);
        }

        static void GtAnswer(Case c)
        {
            foreach (var q in c.resolveQuestions)
            {
                string right = q.correctAnswers != null && q.correctAnswers.Count > 0 ? q.correctAnswers[0] : ""; Human h; Evidence ev; NewAddress ad; int id;
                int purp = c.caseType == Case.CaseType.murder ? AllMurders().OrderBy(x => x.m.murderID).Last().m.murdererID : c.job.purpID;
                if (q.inputType == Case.InputType.citizen && int.TryParse(right, out id) && CityData.Instance.GetHuman(id, out h, false)) q.input = h.GetCitizenName();
                else if (q.inputType == Case.InputType.location && int.TryParse(right, out id) && CityData.Instance.addressDictionary.TryGetValue(id, out ad)) q.input = ad.name;
                else if (q.inputType == Case.InputType.item && Toolbox.Instance.TryGetEvidence(right, out ev)) { q.input = ev.GetNameForDataKey(Evidence.DataKey.name); q.inputtedEvidence = right; }
                else if (q.inputType == Case.InputType.arrestPurp && !c.suspectsDetained.Contains(purp)) { c.suspectsDetained.Add(purp); GtHuman(purp.ToString()).ai.SetRestrained(true, 10f); }
                q.UpdateValid(c); q.UpdateCorrect(c, false);
            }
            c.ValidationCheck();
        }

        static object GtCase(Case c)
        {
            string Objectives(Il2CppSystem.Collections.Generic.List<Objective> l) { var r = new List<string>(); if (l != null) foreach (var o in l) if (o != null) r.Add(o.queueElement.entryRef + (o.isComplete ? " +" : "") + (o.isCancelled ? " x" : "") + (!string.IsNullOrEmpty(o.queueElement.resolveQuestion) ? " ?" + o.queueElement.resolveQuestion : "")); r.Sort(); return string.Join("; ", r); }
            var qs = new List<string>(); if (c.resolveQuestions != null) foreach (var q in c.resolveQuestions) qs.Add($"{q.name}: '{q.input}' of [{(q.correctAnswers != null ? string.Join(",", q.correctAnswers.ToArray()) : "")}] {q.inputType} valid={q.isValid} correct={q.isCorrect} progress={q.progress:F1}");
            return Obj("name", c.name, "type", c.caseType.ToString(), "status", c.caseStatus.ToString(), "job", c.jobReference, "solved", c.isSolved, "handInValid", c.handInValid, "active", CasePanelController.Instance.activeCase == c, "pinned", c.caseElements.Count, "open", Objectives(c.currentActiveObjectives), "later", Objectives(c.inactiveCurrentObjectives), "ended", Objectives(c.endedObjectives), "questions", qs);
        }

        static object GtJob(SideJob j)
        {
            if (j == null) return null;
            var items = new SortedSet<string>(); if (j.activeJobItems != null) foreach (var kv in j.activeJobItems) items.Add(kv.Key + "=" + PresetNameOf(kv.Value) + (kv.Value != null ? " " + GidOf(kv.Value) : ""));
            var lines = new SortedSet<string>(); if (j.dialog != null) foreach (var d in j.dialog) lines.Add(d.humanID + ":" + d.dialogRef);
            return Obj("kind", j.presetStr, "state", j.state.ToString(), "taken", j.accepted, "failed", j.failed, "phase", j.phase, "info", j.knowHandInLocation, "reward", j.reward, "poster", j.posterID, "purp", j.purpID, "note", j.post != null && !j.post.rem,
                "intro", j.intro, "handIn", j.handIn, "items", items, "lines", lines, "case", j.thisCase != null ? GtCase(j.thisCase) : null);
        }

        // One line per thing: kind, id, state. `gt.py diff` compares the files of two games.
        static int GtDump(string file)
        {
            var cd = CityData.Instance; var c = CultureInfo.InvariantCulture; int n = 0;
            using var f = new StreamWriter(file);
            void Line(string s) { f.WriteLine(s); n++; }
            foreach (var i in cd.interactableDirectory)
                if (i != null && !IsPuppetId(i.id))
                    Line("item " + GidOf(i) + " " + PresetNameOf(i) + "|" + GtFlags(i) + "|" + i.val.ToString("F1", c) + "|" + (i.inInventory != null ? i.inInventory.humanID : 0) + "|" + (i.inInventory != null ? "" : Mathf.RoundToInt(i.wPos.x * 2) + "," + Mathf.RoundToInt(i.wPos.y * 2) + "," + Mathf.RoundToInt(i.wPos.z * 2)));
            foreach (var kv in cd.doorDictionary) Line("door " + kv.Key + " " + (Mathf.Abs(kv.Value.ajar) > 0.5f) + "|" + kv.Value.isLocked + "|" + kv.Value.isJammed);
            foreach (var kv in cd.roomDictionary) Line("light " + kv.Key + " " + kv.Value.mainLightStatus);
            foreach (var kv in cd.roomDictionary) Line("gas " + kv.Key + " " + (kv.Value.gasLevel > 0.1f) + "|" + kv.Value.steamOn);
            foreach (var h in cd.citizenDirectory)
                if (h != null && !h.isPlayer && !IsPuppetId(h.humanID)) Line("citizen " + h.humanID + " " + h.isDead + "|" + (h.ai != null && h.ai.ko) + "|" + (h.ai != null && h.ai.restrained));
            foreach (var kv in cd.addressDictionary) Line("place " + kv.Key + " " + kv.Value.isCrimeScene + "|" + kv.Value.alarmActive);
            return n;
        }
    }
}
