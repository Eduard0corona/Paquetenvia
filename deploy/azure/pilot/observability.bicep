// ENV-001 pilot (PILOT-REAL-PEOPLE), stage 5 of 5: OBS-002 alerts, action group and workbook, and the SCL-007
// PostgreSQL connection and resource alerts.
// The OBS-002 alerts and the workbook read the Container Apps console and system logs that platform.bicep already
// sends to Log Analytics. The queries use only the OBS-002 structured events (fixed lane, job and outcome
// names, status classes and counts; see docs/development/obs-002-pilot-observability.md), so no alert,
// notification or workbook ever shows a payload, token, tenant or personal datum. The SCL-007 alerts read five
// platform metrics of the PostgreSQL server: the connection count, CPU, memory and storage percent, and the CPU credits
// left.
targetScope = 'resourceGroup'

param location string = resourceGroup().location

@description('E-mail that receives the OBS-002 alerts. No default: the owner supplies it in observability.parameters.json.')
@minLength(6)
param alertEmailAddress string

@description('Outbox lag: oldest claimed message waited longer than this many seconds after it became available.')
@minValue(60)
@maxValue(3600)
param outboxLagThresholdSeconds int = 300

@description('API 5xx: minimum 5xx responses in the window before the rate is considered.')
@minValue(1)
param http5xxMinimumCount int = 5

@description('API 5xx: alert when 5xx responses are at least this percentage of all responses in the window.')
@minValue(1)
@maxValue(100)
param http5xxPercentThreshold int = 5

@description('Readiness: probe failures or restart events per app in the window before alerting.')
@minValue(1)
param readinessEventThreshold int = 3

// OPS-002-RESTORE-FOLLOWS-SERVER-2026-10-20: the server the SCL-007 alerts watch. The workflow passes the postgresName
// output of platform.bicep, so the alerts follow PILOT_POSTGRES_SERVER_NAME; the default is the same as platform.bicep's.
@description('PostgreSQL flexible server the SCL-007 alerts watch (the postgresName output of platform.bicep).')
@minLength(3)
@maxLength(63)
param postgresServerName string = 'pg-pv-pilot-${uniqueString(subscription().id, resourceGroup().id)}'

var suffix = uniqueString(subscription().id, resourceGroup().id)
var tags = {
  project: 'Paquetenvia'
  environment: 'PILOT'
  contract: 'ENV-001'
  dataClassification: 'REAL_PEOPLE'
  cleanupGroup: 'ENV-001'
}

// Log search alerts are billed per rule by evaluation frequency (Azure Retail Prices API, mexicocentral,
// 2026-09-28): PT15M 0.55, PT10M 1.10, PT5M 1.65 USD per month. Seven rules, all at PT15M = 3.85 USD per
// month (OBS-002-ALERTS-15MIN-COST-2026-10-02: readiness also every 15 minutes, window 15 minutes;
// PRIVACY-RETENTION-ALARM-2026-12-27 added the sixth, privacy retention; IDEMPOTENCY-PURGE-ALARM-2026-12-27 the
// seventh, the idempotency key purge). The workbook is free and the first 1,000 alert e-mails per month are free.
// Metric alerts are billed per monitored time series, whatever the frequency
// (azure.microsoft.com/en-us/pricing/details/monitor): the six SCL-007 rules are 6 series, inside the 10 free per
// resource, otherwise about 0.10 USD per series per month (SCL-007-POSTGRES-CONNECTION-ALERT-2026-10-14: the two
// connection rules; SCL-007-POSTGRES-RESOURCE-ALERTS-2026-10-20: the four resource rules).

// Event ids in the queries: 4601 OutboxLaneSummary, 4602 ScheduledJobCycle, 4603 HttpStatusSummary
// (Paqueteria.Infrastructure.Observability.TelemetryEvents) and 4004 OutboxRetentionLaneCompleted (OPS-004).
// One line without an event id: the cycle line of the privacy.retention job, read only by the privacy retention rule,
// by its logger category and State.Outcome (see privacyJobQuery).
// Apps: ca-pv-pilot-api, ca-pv-pilot-worker, ca-pv-pilot-web (apps.bicep).

resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2025-02-01' existing = {
  name: 'law-pv-pilot-${suffix}'
}

// platform.bicep (stage 2) creates or adopts the server; the SCL-007 connection and resource alerts watch it.
resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' existing = {
  name: postgresServerName
}

resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: 'ag-pv-pilot-ops'
  location: 'Global'
  tags: tags
  properties: {
    groupShortName: 'pvpilotops'
    enabled: true
    emailReceivers: [
      {
        name: 'owner'
        emailAddress: alertEmailAddress
        useCommonAlertSchema: true
      }
    ]
  }
}

// ---------------------------------------------------------------- queries
var laneSummaries = '''
ContainerAppConsoleLogs_CL
| where ContainerAppName_s in ("ca-pv-pilot-api", "ca-pv-pilot-worker")
| where Log_s has "4601"
| extend e = parse_json(Log_s)
| where toint(e.EventId) == 4601
| extend Lane = tostring(e.State.Lane), Claimed = tolong(e.State.Claimed), Dead = tolong(e.State.Dead),
    LoopFailures = tolong(e.State.LoopFailures), MaxClaimAgeMs = tolong(e.State.MaxClaimAgeMs)
'''

// Lag or stall: a lane whose oldest claimed message waited too long, whose loop keeps failing, or
// that wrote no summary at all in the window (the dispatcher loop stopped or the host is down).
var outboxLagQuery = 'let lagMs = ${outboxLagThresholdSeconds * 1000};\nlet summaries = ${laneSummaries}| summarize Reports = count(), MaxClaimAgeMs = max(MaxClaimAgeMs), LoopFailures = sum(LoopFailures) by Lane;\n${outboxLagTail}'
var outboxLagTail = '''
datatable(Lane: string)["notifications", "dispatch", "realtime_business", "realtime_location"]
| join kind=leftouter summaries on Lane
| extend Reports = coalesce(Reports, long(0)), MaxClaimAgeMs = coalesce(MaxClaimAgeMs, long(0)), LoopFailures = coalesce(LoopFailures, long(0))
| where Reports == 0 or MaxClaimAgeMs > lagMs or LoopFailures >= 10
| project Lane, Reports, MaxClaimAgeMs, LoopFailures
'''

var deadGrowthQuery = '${laneSummaries}| summarize Dead = sum(Dead) by Lane\n| where Dead > 0\n'

// Retention (OPS-004 lane result 4004) or any scheduled job cycle (4602) failed, or retention wrote no
// successful lane result for an hour (it runs every 15 minutes over two lanes).
var jobFailureQuery = '''
ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-pv-pilot-worker"
| where Log_s has "4004" or Log_s has "4602"
| extend e = parse_json(Log_s)
| extend EventId = toint(e.EventId), Outcome = tostring(e.State.Outcome), Job = tostring(e.State.Job), Lane = tostring(e.State.Lane)
| where EventId in (4004, 4602)
| summarize Failures = countif(Outcome == "failure"), RetentionSuccesses = countif(EventId == 4004 and Outcome == "success"),
    FailedJobs = make_set_if(Job, EventId == 4602 and Outcome == "failure", 10), FailedRetentionLanes = make_set_if(Lane, EventId == 4004 and Outcome == "failure", 4)
| where Failures > 0 or RetentionSuccesses == 0
'''

// PRIVACY-RETENTION-ALARM-2026-12-27 (owner answer X30, "Agregar la alarma (Recommended)"): the privacy.retention job
// (AI-08 OPS-006, hourly, Worker only) finished no cycle in the 3-hour window, or one of its cycles ended capped. Every
// finished cycle counts, a failed one included: a failed cycle already fires the job-failure rule, so this rule is about
// a job that stopped running. A capped cycle erased its batch limit (10 batches per organization and step) and left the
// rest for the next cycle; it is not a failure, so its 4602 line says success, and only the job's own cycle line says
// capped. That line has no event id: it is matched by its logger category (the job's class) and State.Outcome, never by
// message text, and it carries counts only (never an identifier). On a fresh deployment the Worker runs a first cycle
// as it starts, before this stage deploys; if its 4602 line has not reached the workspace at the first evaluation, the
// rule fires once and resolves at the next. The rule expects the job on: it exists only while the Worker runs
// privacy.retention (guard P21 follows the Worker setting that guard P19 pins).
var privacyJobQuery = '''
ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-pv-pilot-worker"
| where Log_s has "4602" or Log_s has "capped"
| extend e = parse_json(Log_s)
| extend EventId = toint(e.EventId), Category = tostring(e.Category), Job = tostring(e.State.Job), Outcome = tostring(e.State.Outcome)
| where (EventId == 4602 and Job == "privacy.retention")
    or (Category == "Paqueteria.Infrastructure.Privacy.Retention.PrivacyRetentionJob" and Outcome == "capped")
| summarize Cycles = countif(EventId == 4602), CappedCycles = countif(Outcome == "capped")
| where Cycles == 0 or CappedCycles > 0
'''

// IDEMPOTENCY-PURGE-ALARM-2026-12-27 (owner answers X32, "Pruebas y aviso (Recommended)", and X33, "Regla propia,
// 0.55 USD al mes (Recommended)"): the OPS-003 idempotency key purge (Worker only, every 15 minutes) finished no
// successful cycle in the last hour. Its keys hold an unkeyed SHA-256 of requests that include a typed reason or
// description, deleted once expired and older than 72 hours. Only a success counts: a failed cycle deletes no batch
// after the one that failed, and sqr-pv-pilot-job-failure may already be fired by another job (in count-only mode,
// DRY_RUN_RECORDS_DUE of privacy.retention), so it sends no e-mail for this one. Cycles counts every finished cycle,
// so the result tells absence (Cycles 0) from failing cycles. A cycle that deletes nothing writes only its 4602 line,
// which is why the rule reads that line. It is a rule of its own, not part of sqr-pv-pilot-privacy-retention: a
// stateful rule already fired by one cause sends no e-mail for another, and that rule goes away or is disabled when
// privacy.retention stops. It exists exactly while the Worker runs the purge (guard P21 follows the setting P19 pins).
var idempotencyPurgeQuery = '''
ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-pv-pilot-worker"
| where Log_s has "4602"
| extend e = parse_json(Log_s)
| extend EventId = toint(e.EventId), Job = tostring(e.State.Job), Outcome = tostring(e.State.Outcome)
| where EventId == 4602 and Job == "operations.cleanup.idempotency-keys"
| summarize Cycles = count(), Successes = countif(Outcome == "success")
| where Successes == 0
'''

// Readiness degradation: probe failures, crash loops and restarts reported by the platform.
var readinessQuery = 'let threshold = ${readinessEventThreshold};\n${readinessTail}'
var readinessTail = '''
ContainerAppSystemLogs_CL
| where ContainerAppName_s in ("ca-pv-pilot-api", "ca-pv-pilot-worker", "ca-pv-pilot-web")
| where Reason_s in~ ("ProbeFailed", "ContainerCrashing", "ContainerBackOff", "BackOff", "ContainerTerminated", "ReplicaUnhealthy")
    or (Type_s =~ "Warning" and Log_s has "probe")
| summarize Events = count() by ContainerAppName_s, Reason_s
| where Events >= threshold
'''

var http5xxQuery = 'let minimum5xx = ${http5xxMinimumCount};\nlet percent = ${http5xxPercentThreshold};\n${http5xxTail}'
var http5xxTail = '''
ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-pv-pilot-api"
| where Log_s has "4603"
| extend e = parse_json(Log_s)
| where toint(e.EventId) == 4603
| summarize Total = sum(tolong(e.State.Total)), Status5xx = sum(tolong(e.State.Status5xx))
| where Status5xx >= minimum5xx and Status5xx * 100.0 / Total >= percent
'''

var rules = [
  {
    name: 'sqr-pv-pilot-outbox-lag'
    displayName: 'PILOT outbox lag or stalled lane'
    description: 'OBS-002: an outbox lane claimed a message that waited too long, keeps failing its loop, or reported nothing for 15 minutes.'
    severity: 2
    frequency: 'PT15M'
    window: 'PT15M'
    query: outboxLagQuery
  }
  {
    name: 'sqr-pv-pilot-outbox-dead'
    displayName: 'PILOT outbox DEAD growth'
    description: 'OBS-002: at least one outbox message was settled DEAD in the last 15 minutes.'
    severity: 2
    frequency: 'PT15M'
    window: 'PT15M'
    query: deadGrowthQuery
  }
  {
    name: 'sqr-pv-pilot-job-failure'
    displayName: 'PILOT retention or scheduled job failure'
    description: 'OBS-002: OPS-004 retention or a scheduled Worker job failed, or retention reported no success for an hour.'
    severity: 2
    frequency: 'PT15M'
    window: 'PT1H'
    query: jobFailureQuery
  }
  {
    name: 'sqr-pv-pilot-privacy-retention'
    displayName: 'PILOT privacy retention stopped or capped'
    description: 'OBS-002 and OPS-006: the privacy.retention job finished no cycle in 3 hours, or one of its cycles ended capped with records left for the next cycle.'
    severity: 2
    frequency: 'PT15M'
    window: 'PT3H'
    query: privacyJobQuery
  }
  {
    name: 'sqr-pv-pilot-idempotency-purge'
    displayName: 'PILOT idempotency key purge stopped'
    description: 'OBS-002 and OPS-003: the idempotency key purge finished no successful cycle in the last hour, so expired keys older than 72 hours are not being deleted.'
    severity: 2
    frequency: 'PT15M'
    window: 'PT1H'
    query: idempotencyPurgeQuery
  }
  {
    name: 'sqr-pv-pilot-readiness'
    displayName: 'PILOT readiness degradation'
    description: 'OBS-002: repeated probe failures, crash loops or restarts of the API, Worker or Web in the last 15 minutes.'
    severity: 1
    frequency: 'PT15M'
    window: 'PT15M'
    query: readinessQuery
  }
  {
    name: 'sqr-pv-pilot-api-5xx'
    displayName: 'PILOT API 5xx rate'
    description: 'OBS-002: the API answered too many 5xx responses in the last 15 minutes.'
    severity: 2
    frequency: 'PT15M'
    window: 'PT15M'
    query: http5xxQuery
  }
]

resource alertRules 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = [for rule in rules: {
  name: rule.name
  location: location
  tags: tags
  kind: 'LogAlert'
  properties: {
    displayName: rule.displayName
    description: rule.description
    severity: rule.severity
    enabled: true
    evaluationFrequency: rule.frequency
    windowSize: rule.window
    scopes: [
      logAnalytics.id
    ]
    // The _CL tables appear only after the first container logs; the queries are checked statically.
    skipQueryValidation: true
    // Stateful: one notification when a condition starts and one when it resolves.
    autoMitigate: true
    criteria: {
      allOf: [
        {
          query: rule.query
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    actions: {
      actionGroups: [
        actionGroup.id
      ]
    }
  }
}]

// ---------------------------------------------------------------- SCL-007 PostgreSQL connections (metric alerts)
// SCL-007-POSTGRES-CONNECTION-ALERT-2026-10-14 (owner: "Sí, 80 % y 95 % (Recommended)" and "Máximo en 5 min, cada
// minuto (Recommended)"). The B1ms server has 35 user connections (50 max_connections, 15 reserved by Azure); the
// runtime pools hold 24 at most (docs/development/scl-007-pool-per-role.md). The alerts are the backstop when the
// pools are unbalanced by hand or a revision change briefly holds two sets of pools.
// Metric `active_connections` (Microsoft.DBforPostgreSQL/flexibleServers, Count, PT1M; learn.microsoft.com
// azure-monitor/reference/supported-metrics/microsoft-dbforpostgresql-flexibleservers-metrics): every connection
// in pg_stat_activity, whatever its state. Maximum of the one-minute samples in the last 5 minutes, checked every
// minute, so a single sample at the threshold fires. Stateful: one e-mail when it fires and one when it resolves.
// Thresholds are literal on purpose (guard P21 pins them): 28 = 80 % and 33 = 95 % of the 35 user connections
// (AI-15 connection_pool_utilization warning 0.8 and critical 0.95).
resource postgresConnectionsWarning 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'mar-pv-pilot-pg-connections-warning'
  location: 'global'
  tags: tags
  properties: {
    description: 'SCL-007: the pilot PostgreSQL server reached 28 connections (80 % of its 35 user connections) in the last 5 minutes.'
    severity: 2
    enabled: true
    scopes: [
      postgres.id
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT5M'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: 'active-connections'
          metricNamespace: 'Microsoft.DBforPostgreSQL/flexibleServers'
          metricName: 'active_connections'
          timeAggregation: 'Maximum'
          operator: 'GreaterThanOrEqual'
          threshold: 28
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroup.id
      }
    ]
  }
}

resource postgresConnectionsCritical 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'mar-pv-pilot-pg-connections-critical'
  location: 'global'
  tags: tags
  properties: {
    description: 'SCL-007: the pilot PostgreSQL server reached 33 connections (95 % of its 35 user connections) in the last 5 minutes.'
    severity: 1
    enabled: true
    scopes: [
      postgres.id
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT5M'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: 'active-connections'
          metricNamespace: 'Microsoft.DBforPostgreSQL/flexibleServers'
          metricName: 'active_connections'
          timeAggregation: 'Maximum'
          operator: 'GreaterThanOrEqual'
          threshold: 33
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroup.id
      }
    ]
  }
}

// ---------------------------------------------------------------- SCL-007 PostgreSQL resources (metric alerts)
// SCL-007-POSTGRES-RESOURCE-ALERTS-2026-10-20 (owner: "CPU, memoria y disco (Recommended)", "Un nivel, de aviso
// (Recommended)", "CPU 70, memoria 80, disco 70 (Recommended)", "Sí, agregarla (Recommended)" and "Menos de 72 (25 %)
// (Recommended)"). Four rules with one level each, the warning (severity 2, as the connection warning), on the same
// server, stateful and through the same action group as the connection alerts. Metrics of
// Microsoft.DBforPostgreSQL/flexibleServers (learn.microsoft.com azure-monitor/reference/supported-metrics/
// microsoft-dbforpostgresql-flexibleservers-metrics), each sampled every minute (PT1M), aggregations Average, Maximum
// and Minimum:
// - cpu_percent (Percent): the Average over 30 minutes at 70 or more, AI-15 db_cpu_utilization (warning 0.7, window
//   30m; docs/normative/v0.6/specs/AI-15_SCALABILITY_CONTRACT.yaml);
// - memory_percent (Percent): the Maximum over 5 minutes at 80 or more;
// - storage_percent (Percent): the Maximum over 5 minutes at 70 or more, 22.4 of the 32 GiB set in platform.bicep, so it
//   fires before autogrow doubles the disk at 80 % and before the server turns read-only at 95 % or under 5 GiB free;
//   after an autogrow the same 70 % is of the larger disk;
// - cpu_credits_remaining (Count, dimension LogicalServerName): the Minimum over 5 minutes at 72 or fewer, 25 % of the
//   288 credits a B1ms banks at most (12 per hour; the Bv1-series VM page, to be confirmed on the real server).
// Evaluated every minute. No dimension filter: each rule watches the one server, one time series. Thresholds are
// literal on purpose (guard P21 pins them), so observability.parameters.json cannot change them.
resource postgresCpuWarning 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'mar-pv-pilot-pg-cpu-warning'
  location: 'global'
  tags: tags
  properties: {
    description: 'SCL-007: the pilot PostgreSQL server averaged 70 % CPU or more over the last 30 minutes.'
    severity: 2
    enabled: true
    scopes: [
      postgres.id
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT30M'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: 'cpu-percent'
          metricNamespace: 'Microsoft.DBforPostgreSQL/flexibleServers'
          metricName: 'cpu_percent'
          timeAggregation: 'Average'
          operator: 'GreaterThanOrEqual'
          threshold: 70
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroup.id
      }
    ]
  }
}

resource postgresMemoryWarning 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'mar-pv-pilot-pg-memory-warning'
  location: 'global'
  tags: tags
  properties: {
    description: 'SCL-007: the pilot PostgreSQL server reached 80 % memory in the last 5 minutes.'
    severity: 2
    enabled: true
    scopes: [
      postgres.id
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT5M'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: 'memory-percent'
          metricNamespace: 'Microsoft.DBforPostgreSQL/flexibleServers'
          metricName: 'memory_percent'
          timeAggregation: 'Maximum'
          operator: 'GreaterThanOrEqual'
          threshold: 80
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroup.id
      }
    ]
  }
}

resource postgresStorageWarning 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'mar-pv-pilot-pg-storage-warning'
  location: 'global'
  tags: tags
  properties: {
    description: 'SCL-007: the pilot PostgreSQL server reached 70 % storage in the last 5 minutes (22.4 of 32 GiB; autogrow at 80 %, read-only at 95 %).'
    severity: 2
    enabled: true
    scopes: [
      postgres.id
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT5M'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: 'storage-percent'
          metricNamespace: 'Microsoft.DBforPostgreSQL/flexibleServers'
          metricName: 'storage_percent'
          timeAggregation: 'Maximum'
          operator: 'GreaterThanOrEqual'
          threshold: 70
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroup.id
      }
    ]
  }
}

resource postgresCpuCreditsWarning 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'mar-pv-pilot-pg-cpu-credits-warning'
  location: 'global'
  tags: tags
  properties: {
    description: 'SCL-007: the pilot PostgreSQL server had 72 CPU credits or fewer in the last 5 minutes (25 % of the 288 a B1ms banks).'
    severity: 2
    enabled: true
    scopes: [
      postgres.id
    ]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT5M'
    autoMitigate: true
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          criterionType: 'StaticThresholdCriterion'
          name: 'cpu-credits-remaining'
          metricNamespace: 'Microsoft.DBforPostgreSQL/flexibleServers'
          metricName: 'cpu_credits_remaining'
          timeAggregation: 'Minimum'
          operator: 'LessThanOrEqual'
          threshold: 72
        }
      ]
    }
    actions: [
      {
        actionGroupId: actionGroup.id
      }
    ]
  }
}

// ---------------------------------------------------------------- workbook (free)
var workbookQueries = {
  httpByStatusClass: '''
ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-pv-pilot-api" and Log_s has "4603"
| extend e = parse_json(Log_s)
| where toint(e.EventId) == 4603
| summarize ["2xx"] = sum(tolong(e.State.Status2xx)), ["3xx"] = sum(tolong(e.State.Status3xx)), ["4xx"] = sum(tolong(e.State.Status4xx)), ["5xx"] = sum(tolong(e.State.Status5xx)) by bin(TimeGenerated, 15m)
| order by TimeGenerated asc
'''
  jobOutcomes: '''
ContainerAppConsoleLogs_CL
| where ContainerAppName_s == "ca-pv-pilot-worker" and (Log_s has "4602" or Log_s has "4004")
| extend e = parse_json(Log_s)
| extend EventId = toint(e.EventId)
| where EventId in (4602, 4004)
| extend Job = iff(EventId == 4004, strcat("outbox.retention/", tostring(e.State.Lane)), tostring(e.State.Job)), Outcome = tostring(e.State.Outcome)
| summarize Cycles = count(), LastSeen = max(TimeGenerated) by Job, Outcome
| order by Job asc, Outcome asc
'''
  laneSummaries: '''
ContainerAppConsoleLogs_CL
| where ContainerAppName_s in ("ca-pv-pilot-api", "ca-pv-pilot-worker") and Log_s has "4601"
| extend e = parse_json(Log_s)
| where toint(e.EventId) == 4601
| summarize Claimed = sum(tolong(e.State.Claimed)), Processed = sum(tolong(e.State.Processed)), Retry = sum(tolong(e.State.Retry)),
    Dead = sum(tolong(e.State.Dead)), LoopFailures = sum(tolong(e.State.LoopFailures)), MaxClaimAgeMs = max(tolong(e.State.MaxClaimAgeMs)),
    LastSummary = max(TimeGenerated) by Lane = tostring(e.State.Lane)
| order by Lane asc
'''
  platformEvents: '''
ContainerAppSystemLogs_CL
| where ContainerAppName_s in ("ca-pv-pilot-api", "ca-pv-pilot-worker", "ca-pv-pilot-web")
| where Type_s =~ "Warning" or Reason_s in~ ("ProbeFailed", "ContainerCrashing", "ContainerBackOff", "BackOff", "ContainerTerminated", "ReplicaUnhealthy")
| summarize Events = count() by bin(TimeGenerated, 1h), ContainerAppName_s, Reason_s
| order by TimeGenerated desc
'''
}

var workbookItems = [
  {
    type: 1
    name: 'intro'
    content: {
      json: '## Paquetenvia pilot (OBS-002)\nCounts and fixed names only: no payloads, tokens, tenants or personal data.'
    }
  }
  {
    type: 3
    name: 'http-status-classes'
    content: {
      version: 'KqlItem/1.0'
      title: 'API responses by status class (15 min)'
      query: workbookQueries.httpByStatusClass
      queryType: 0
      resourceType: 'microsoft.operationalinsights/workspaces'
      visualization: 'timechart'
      timeContext: {
        durationMs: 86400000
      }
    }
  }
  {
    type: 3
    name: 'worker-job-outcomes'
    content: {
      version: 'KqlItem/1.0'
      title: 'Worker job outcomes (24 h)'
      query: workbookQueries.jobOutcomes
      queryType: 0
      resourceType: 'microsoft.operationalinsights/workspaces'
      visualization: 'table'
      timeContext: {
        durationMs: 86400000
      }
    }
  }
  {
    type: 3
    name: 'outbox-lanes'
    content: {
      version: 'KqlItem/1.0'
      title: 'Outbox lanes (24 h)'
      query: workbookQueries.laneSummaries
      queryType: 0
      resourceType: 'microsoft.operationalinsights/workspaces'
      visualization: 'table'
      timeContext: {
        durationMs: 86400000
      }
    }
  }
  {
    type: 3
    name: 'platform-events'
    content: {
      version: 'KqlItem/1.0'
      title: 'Probe failures and restarts (7 d)'
      query: workbookQueries.platformEvents
      queryType: 0
      resourceType: 'microsoft.operationalinsights/workspaces'
      visualization: 'table'
      timeContext: {
        durationMs: 604800000
      }
    }
  }
]

resource workbook 'Microsoft.Insights/workbooks@2023-06-01' = {
  name: guid(resourceGroup().id, 'obs-002-pilot-workbook')
  location: location
  tags: tags
  kind: 'shared'
  properties: {
    displayName: 'Paquetenvia pilot operations (OBS-002)'
    category: 'workbook'
    sourceId: logAnalytics.id
    serializedData: string({
      version: 'Notebook/1.0'
      items: workbookItems
      isLocked: false
      fallbackResourceIds: [
        logAnalytics.id
      ]
    })
  }
}

output actionGroupName string = actionGroup.name
output alertRuleNames array = [for (rule, i) in rules: alertRules[i].name]
output workbookName string = workbook.name
output connectionAlertNames array = [
  postgresConnectionsWarning.name
  postgresConnectionsCritical.name
]
output resourceAlertNames array = [
  postgresCpuWarning.name
  postgresMemoryWarning.name
  postgresStorageWarning.name
  postgresCpuCreditsWarning.name
]
