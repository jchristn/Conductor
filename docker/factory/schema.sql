-- Conductor Factory Database Schema
-- This file creates all tables, indices, and default records
-- matching a clean first-run initialization of Conductor.
--
-- Usage: sqlite3 conductor.db < schema.sql

PRAGMA journal_mode=WAL;
PRAGMA foreign_keys=ON;

-- Tenants
CREATE TABLE IF NOT EXISTS tenants (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    active INTEGER NOT NULL DEFAULT 1,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    labels TEXT,
    tags TEXT,
    metadata TEXT
);
CREATE INDEX IF NOT EXISTS idx_tenants_name ON tenants(name);
CREATE INDEX IF NOT EXISTS idx_tenants_active ON tenants(active);
CREATE INDEX IF NOT EXISTS idx_tenants_createdutc ON tenants(createdutc);

-- Users
CREATE TABLE IF NOT EXISTS users (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    firstname TEXT NOT NULL,
    lastname TEXT NOT NULL,
    email TEXT NOT NULL,
    password TEXT NOT NULL,
    active INTEGER NOT NULL DEFAULT 1,
    isadmin INTEGER NOT NULL DEFAULT 0,
    istenantadmin INTEGER NOT NULL DEFAULT 0,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    labels TEXT,
    tags TEXT,
    metadata TEXT,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_users_tenantid ON users(tenantid);
CREATE INDEX IF NOT EXISTS idx_users_email ON users(email);
CREATE INDEX IF NOT EXISTS idx_users_active ON users(active);
CREATE INDEX IF NOT EXISTS idx_users_createdutc ON users(createdutc);

-- Credentials
CREATE TABLE IF NOT EXISTS credentials (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    userid TEXT NOT NULL,
    name TEXT,
    bearertoken TEXT NOT NULL UNIQUE,
    active INTEGER NOT NULL DEFAULT 1,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    labels TEXT,
    tags TEXT,
    metadata TEXT,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE,
    FOREIGN KEY (userid) REFERENCES users(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_credentials_tenantid ON credentials(tenantid);
CREATE INDEX IF NOT EXISTS idx_credentials_userid ON credentials(userid);
CREATE INDEX IF NOT EXISTS idx_credentials_bearertoken ON credentials(bearertoken);
CREATE INDEX IF NOT EXISTS idx_credentials_active ON credentials(active);

-- Administrators
CREATE TABLE IF NOT EXISTS administrators (
    id TEXT PRIMARY KEY,
    email TEXT NOT NULL UNIQUE,
    passwordsha256 TEXT NOT NULL,
    firstname TEXT,
    lastname TEXT,
    active INTEGER NOT NULL DEFAULT 1,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_administrators_email ON administrators(email);
CREATE INDEX IF NOT EXISTS idx_administrators_active ON administrators(active);

-- Model Runner Endpoints
CREATE TABLE IF NOT EXISTS modelrunnerendpoints (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    name TEXT NOT NULL,
    hostname TEXT NOT NULL,
    port INTEGER NOT NULL,
    apikey TEXT,
    apitype INTEGER NOT NULL DEFAULT 0,
    usessl INTEGER NOT NULL DEFAULT 0,
    timeoutms INTEGER NOT NULL DEFAULT 60000,
    active INTEGER NOT NULL DEFAULT 1,
    healthcheckurl TEXT DEFAULT '/',
    healthcheckmethod INTEGER NOT NULL DEFAULT 0,
    healthcheckintervalms INTEGER NOT NULL DEFAULT 5000,
    healthchecktimeoutms INTEGER NOT NULL DEFAULT 5000,
    healthcheckexpectedstatuscode INTEGER NOT NULL DEFAULT 200,
    unhealthythreshold INTEGER NOT NULL DEFAULT 2,
    healthythreshold INTEGER NOT NULL DEFAULT 2,
    healthcheckuseauth INTEGER NOT NULL DEFAULT 0,
    healthcheckenabled INTEGER NOT NULL DEFAULT 1,
    healthcheckrequestbody TEXT,
    anthropicversion TEXT,
    maxparallelrequests INTEGER NOT NULL DEFAULT 4,
    weight INTEGER NOT NULL DEFAULT 1,
    servicestate INTEGER NOT NULL DEFAULT 0,
    rigmonitor TEXT,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    labels TEXT,
    tags TEXT,
    metadata TEXT,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_mre_tenantid ON modelrunnerendpoints(tenantid);
CREATE INDEX IF NOT EXISTS idx_mre_active ON modelrunnerendpoints(active);
CREATE INDEX IF NOT EXISTS idx_mre_apitype ON modelrunnerendpoints(apitype);

-- Endpoint Groups
CREATE TABLE IF NOT EXISTS endpointgroups (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    name TEXT NOT NULL,
    description TEXT,
    priority INTEGER NOT NULL DEFAULT 0,
    active INTEGER NOT NULL DEFAULT 1,
    trafficweight INTEGER NOT NULL DEFAULT 100,
    endpointids TEXT,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    labels TEXT,
    tags TEXT,
    metadata TEXT,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_eg_tenantid ON endpointgroups(tenantid);
CREATE INDEX IF NOT EXISTS idx_eg_tenant_name ON endpointgroups(tenantid, name);
CREATE INDEX IF NOT EXISTS idx_eg_active ON endpointgroups(active);
CREATE INDEX IF NOT EXISTS idx_eg_lastupdateutc ON endpointgroups(lastupdateutc);

-- Model Definitions
CREATE TABLE IF NOT EXISTS modeldefinitions (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    name TEXT NOT NULL,
    sourceurl TEXT,
    family TEXT,
    parametersize TEXT,
    quantizationlevel TEXT,
    contextwindowsize INTEGER,
    supportsembeddings INTEGER NOT NULL DEFAULT 0,
    supportscompletions INTEGER NOT NULL DEFAULT 1,
    supportsdecisions INTEGER NOT NULL DEFAULT 0,
    active INTEGER NOT NULL DEFAULT 1,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    labels TEXT,
    tags TEXT,
    metadata TEXT,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_md_tenantid ON modeldefinitions(tenantid);
CREATE INDEX IF NOT EXISTS idx_md_name ON modeldefinitions(name);
CREATE INDEX IF NOT EXISTS idx_md_family ON modeldefinitions(family);
CREATE INDEX IF NOT EXISTS idx_md_active ON modeldefinitions(active);

-- Model Configurations
CREATE TABLE IF NOT EXISTS modelconfigurations (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    name TEXT NOT NULL,
    contextwindowsize INTEGER,
    temperature REAL,
    topp REAL,
    topk INTEGER,
    repeatpenalty REAL,
    maxtokens INTEGER,
    model TEXT,
    pinnedembeddingsproperties TEXT,
    pinnedcompletionsproperties TEXT,
    active INTEGER NOT NULL DEFAULT 1,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    labels TEXT,
    tags TEXT,
    metadata TEXT,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_mc_tenantid ON modelconfigurations(tenantid);
CREATE INDEX IF NOT EXISTS idx_mc_name ON modelconfigurations(name);
CREATE INDEX IF NOT EXISTS idx_mc_active ON modelconfigurations(active);
CREATE INDEX IF NOT EXISTS idx_mc_model ON modelconfigurations(model);

-- Model Access Policies
CREATE TABLE IF NOT EXISTS modelaccesspolicies (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    name TEXT NOT NULL,
    description TEXT,
    defaultdecision INTEGER NOT NULL DEFAULT 0,
    active INTEGER NOT NULL DEFAULT 1,
    labels TEXT,
    tags TEXT,
    metadata TEXT,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_map_tenantid ON modelaccesspolicies(tenantid);
CREATE INDEX IF NOT EXISTS idx_map_active ON modelaccesspolicies(active);
CREATE INDEX IF NOT EXISTS idx_map_name ON modelaccesspolicies(name);
CREATE INDEX IF NOT EXISTS idx_map_lastupdateutc ON modelaccesspolicies(lastupdateutc);

CREATE TABLE IF NOT EXISTS modelaccessrules (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    policyid TEXT NOT NULL,
    name TEXT NOT NULL,
    description TEXT,
    priority INTEGER NOT NULL DEFAULT 0,
    effect INTEGER NOT NULL DEFAULT 0,
    subjecttype INTEGER NOT NULL DEFAULT 5,
    subjectid TEXT,
    subjectselector TEXT,
    resourcetype INTEGER NOT NULL DEFAULT 4,
    resourceid TEXT,
    resourceselector TEXT,
    vmrid TEXT,
    actions TEXT,
    active INTEGER NOT NULL DEFAULT 1,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE,
    FOREIGN KEY (policyid) REFERENCES modelaccesspolicies(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_mar_tenantid ON modelaccessrules(tenantid);
CREATE INDEX IF NOT EXISTS idx_mar_policyid ON modelaccessrules(policyid);
CREATE INDEX IF NOT EXISTS idx_mar_active ON modelaccessrules(active);
CREATE INDEX IF NOT EXISTS idx_mar_priority ON modelaccessrules(priority);
CREATE INDEX IF NOT EXISTS idx_mar_effect ON modelaccessrules(effect);
CREATE INDEX IF NOT EXISTS idx_mar_subjecttype ON modelaccessrules(subjecttype);
CREATE INDEX IF NOT EXISTS idx_mar_subjectid ON modelaccessrules(subjectid);
CREATE INDEX IF NOT EXISTS idx_mar_resourcetype ON modelaccessrules(resourcetype);
CREATE INDEX IF NOT EXISTS idx_mar_resourceid ON modelaccessrules(resourceid);
CREATE INDEX IF NOT EXISTS idx_mar_vmrid ON modelaccessrules(vmrid);
CREATE INDEX IF NOT EXISTS idx_mar_lastupdateutc ON modelaccessrules(lastupdateutc);

-- Virtual Model Runners
CREATE TABLE IF NOT EXISTS virtualmodelrunners (
    id TEXT PRIMARY KEY,
    tenantid TEXT NOT NULL,
    name TEXT NOT NULL,
    hostname TEXT,
    basepath TEXT NOT NULL UNIQUE,
    apitype INTEGER NOT NULL DEFAULT 0,
    loadbalancingmode INTEGER NOT NULL DEFAULT 0,
    modelrunnerendpointids TEXT,
    adaptiveloadbalancing TEXT,
    retrysettings TEXT,
    endpointgroups TEXT,
    endpointgroupids TEXT,
    modelconfigurationids TEXT,
    modeldefinitionids TEXT,
    modelconfigurationmappings TEXT,
    timeoutms INTEGER NOT NULL DEFAULT 60000,
    allowembeddings INTEGER NOT NULL DEFAULT 1,
    allowcompletions INTEGER NOT NULL DEFAULT 1,
    allowmodelmanagement INTEGER NOT NULL DEFAULT 0,
    allowdecisions INTEGER NOT NULL DEFAULT 1,
    strictmode INTEGER NOT NULL DEFAULT 0,
    sessionaffinitymode INTEGER NOT NULL DEFAULT 0,
    sessionaffinityheader TEXT,
    sessiontimeoutms INTEGER NOT NULL DEFAULT 600000,
    sessionmaxentries INTEGER NOT NULL DEFAULT 10000,
    requesthistoryenabled INTEGER NOT NULL DEFAULT 1,
    loadbalancingpolicyid TEXT,
    modelaccesspolicyid TEXT,
    active INTEGER NOT NULL DEFAULT 1,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL,
    labels TEXT,
    tags TEXT,
    metadata TEXT,
    FOREIGN KEY (tenantid) REFERENCES tenants(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_vmr_tenantid ON virtualmodelrunners(tenantid);
CREATE INDEX IF NOT EXISTS idx_vmr_basepath ON virtualmodelrunners(basepath);
CREATE INDEX IF NOT EXISTS idx_vmr_active ON virtualmodelrunners(active);
CREATE INDEX IF NOT EXISTS idx_vmr_modelaccesspolicyid ON virtualmodelrunners(modelaccesspolicyid);

-- Request History
CREATE TABLE IF NOT EXISTS requesthistory (
    id TEXT PRIMARY KEY,
    tenantguid TEXT NOT NULL,
    virtualmodelrunnerguid TEXT NOT NULL,
    virtualmodelrunnername TEXT NOT NULL,
    requestoruserguid TEXT,
    requestoruseremail TEXT,
    credentialguid TEXT,
    credentialname TEXT,
    loadbalancingpolicyguid TEXT,
    loadbalancingpolicyname TEXT,
    modelaccesspolicyguid TEXT,
    modelaccesspolicyname TEXT,
    modelaccessruleguid TEXT,
    modelaccessrulename TEXT,
    modelaccessdecision TEXT,
    modelaccesswoulddeny INTEGER NOT NULL DEFAULT 0,
    modelendpointguid TEXT,
    modelendpointname TEXT,
    modelendpointurl TEXT,
    modeldefinitionguid TEXT,
    modeldefinitionname TEXT,
    modelconfigurationguid TEXT,
    requestedmodel TEXT,
    effectivemodel TEXT,
    requesttype TEXT,
    routingoutcomecode TEXT,
    selectionstrategy TEXT,
    endpointgroupguid TEXT,
    endpointgroupname TEXT,
    backoffreason TEXT,
    adaptiveselection INTEGER NOT NULL DEFAULT 0,
    policyfallbackused INTEGER NOT NULL DEFAULT 0,
    denialreasoncode TEXT,
    denialreason TEXT,
    reservationguid TEXT,
    reservationname TEXT,
    reservationdecision TEXT,
    reservationreasoncode TEXT,
    reservationwindowstartutc TEXT,
    reservationwindowendutc TEXT,
    sessionaffinityoutcome TEXT,
    mutationsummary TEXT,
    explanationsummary TEXT,
    requestbodyretained INTEGER NOT NULL DEFAULT 0,
    requestbodyredacted INTEGER NOT NULL DEFAULT 0,
    requestheadersredacted INTEGER NOT NULL DEFAULT 0,
    responsebodyretained INTEGER NOT NULL DEFAULT 0,
    responsebodyredacted INTEGER NOT NULL DEFAULT 0,
    responseheadersredacted INTEGER NOT NULL DEFAULT 0,
    requestorsourceip TEXT NOT NULL,
    httpmethod TEXT NOT NULL,
    httpurl TEXT NOT NULL,
    requestbodylength INTEGER NOT NULL,
    responsebodylength INTEGER,
    httpstatus INTEGER,
    firsttokentimems INTEGER,
    responsetimems INTEGER,
    traceid TEXT,
    providerrequestid TEXT,
    providername TEXT,
    prompttokens INTEGER,
    completiontokens INTEGER,
    totaltokens INTEGER,
    tokenspersecondoverall REAL,
    tokenspersecondgeneration REAL,
    cachecreationinputtokens INTEGER,
    cachereadinputtokens INTEGER,
    decisionquestioncount INTEGER,
    analyticscaptured INTEGER NOT NULL DEFAULT 0,
    analyticsversion INTEGER NOT NULL DEFAULT 1,
    dominantstagekind TEXT,
    dominantstagedurationms INTEGER,
    analyticsfailurecode TEXT,
    objectkey TEXT NOT NULL,
    createdutc TEXT NOT NULL,
    requesttransfertype INTEGER NOT NULL DEFAULT 0,
    responsetransfertype INTEGER NOT NULL DEFAULT 0,
    completedutc TEXT,
    FOREIGN KEY (tenantguid) REFERENCES tenants(id),
    FOREIGN KEY (virtualmodelrunnerguid) REFERENCES virtualmodelrunners(id)
);
CREATE INDEX IF NOT EXISTS idx_requesthistory_tenantguid ON requesthistory(tenantguid);
CREATE INDEX IF NOT EXISTS idx_requesthistory_vmrguid ON requesthistory(virtualmodelrunnerguid);
CREATE INDEX IF NOT EXISTS idx_requesthistory_createdutc ON requesthistory(createdutc);
CREATE INDEX IF NOT EXISTS idx_requesthistory_httpstatus ON requesthistory(httpstatus);
CREATE INDEX IF NOT EXISTS idx_requesthistory_requestorsourceip ON requesthistory(requestorsourceip);

CREATE TABLE IF NOT EXISTS requestanalyticsevents (
    id TEXT PRIMARY KEY,
    tenantguid TEXT,
    requesthistoryid TEXT,
    traceid TEXT,
    virtualmodelrunnerguid TEXT,
    virtualmodelrunnername TEXT,
    modelendpointguid TEXT,
    modelendpointname TEXT,
    modelendpointurl TEXT,
    providername TEXT,
    apiformat TEXT,
    modelname TEXT,
    sequence INTEGER NOT NULL DEFAULT 0,
    stagekind TEXT,
    phase TEXT,
    stagename TEXT,
    startedutc TEXT NOT NULL,
    completedutc TEXT,
    durationms INTEGER,
    success INTEGER NOT NULL DEFAULT 1,
    httpstatus INTEGER,
    errortype TEXT,
    errormessage TEXT,
    reservationguid TEXT,
    reservationname TEXT,
    reservationdecision TEXT,
    reservationreasoncode TEXT,
    reservationwindowstartutc TEXT,
    reservationwindowendutc TEXT,
    endpointlimiterwaitms INTEGER,
    requesttoheadersms INTEGER,
    headerstofirsttokenms INTEGER,
    firsttokentolasttokenms INTEGER,
    clienttotalms INTEGER,
    prompttokens INTEGER,
    completiontokens INTEGER,
    totaltokens INTEGER,
    requestbytes INTEGER,
    responsebytes INTEGER,
    tokenspersecond REAL,
    rawprovidermetrics TEXT,
    createdutc TEXT NOT NULL,
    FOREIGN KEY (requesthistoryid) REFERENCES requesthistory(id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_requestanalyticsevents_tenant_created ON requestanalyticsevents(tenantguid, createdutc);
CREATE INDEX IF NOT EXISTS idx_requestanalyticsevents_requesthistoryid ON requestanalyticsevents(requesthistoryid);
CREATE INDEX IF NOT EXISTS idx_requestanalyticsevents_traceid ON requestanalyticsevents(traceid);
CREATE INDEX IF NOT EXISTS idx_requestanalyticsevents_stagekind ON requestanalyticsevents(stagekind);
CREATE INDEX IF NOT EXISTS idx_requestanalyticsevents_endpoint_created ON requestanalyticsevents(modelendpointguid, createdutc);
CREATE INDEX IF NOT EXISTS idx_requestanalyticsevents_vmr_created ON requestanalyticsevents(virtualmodelrunnerguid, createdutc);
CREATE INDEX IF NOT EXISTS idx_requestanalyticsevents_reservation_created ON requestanalyticsevents(reservationguid, createdutc);

CREATE TABLE IF NOT EXISTS analyticssavedreports (
    id TEXT PRIMARY KEY,
    tenantid TEXT,
    owneruserid TEXT,
    name TEXT NOT NULL,
    description TEXT,
    scope TEXT NOT NULL DEFAULT 'Tenant',
    queryjson TEXT NOT NULL,
    displaystatejson TEXT,
    labels TEXT,
    tags TEXT,
    createdutc TEXT NOT NULL,
    lastupdateutc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_asr_tenantid ON analyticssavedreports(tenantid);
CREATE INDEX IF NOT EXISTS idx_asr_owneruserid ON analyticssavedreports(owneruserid);
CREATE INDEX IF NOT EXISTS idx_asr_scope ON analyticssavedreports(scope);
CREATE INDEX IF NOT EXISTS idx_asr_name ON analyticssavedreports(name);
CREATE INDEX IF NOT EXISTS idx_asr_lastupdateutc ON analyticssavedreports(lastupdateutc);

-- Default Records (matching InitializeFirstRunAsync)
-- Note: The application generates unique K-sortable IDs and a random bearer token
-- on first run. These factory defaults use fixed values for reproducibility.
-- SHA256 of 'password' = 5e884898da28047151d0e56f8dc6292773603d0d6aabbdd62a11ef721d1542d8

INSERT INTO administrators (id, email, passwordsha256, firstname, lastname, active, createdutc, lastupdateutc)
VALUES (
    'admin_factory_default_000000000000000000000000',
    'admin@conductor',
    '5e884898da28047151d0e56f8dc6292773603d0d6aabbdd62a11ef721d1542d8',
    'System',
    'Administrator',
    1,
    datetime('now'),
    datetime('now')
);

INSERT INTO tenants (id, name, active, createdutc, lastupdateutc, labels, tags)
VALUES (
    'default',
    'Default Tenant',
    1,
    datetime('now'),
    datetime('now'),
    '[]',
    '{}'
);

INSERT INTO users (id, tenantid, firstname, lastname, email, password, active, isadmin, istenantadmin, createdutc, lastupdateutc, labels, tags)
VALUES (
    'usr_factory_default_0000000000000000000000000',
    'default',
    'Admin',
    'User',
    'admin@conductor',
    'password',
    1,
    1,
    1,
    datetime('now'),
    datetime('now'),
    '[]',
    '{}'
);

INSERT INTO credentials (id, tenantid, userid, name, bearertoken, active, createdutc, lastupdateutc, labels, tags)
VALUES (
    'cred_factory_default_000000000000000000000000',
    'default',
    'usr_factory_default_0000000000000000000000000',
    'Default API Key',
    'factory_default_bearer_token_0000000000000000000000000000000000',
    1,
    datetime('now'),
    datetime('now'),
    '[]',
    '{}'
);
