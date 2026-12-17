{{/* Selector labels: stable for the life of the Deployment, so only the name. */}}
{{- define "erp-mock.selectorLabels" -}}
app.kubernetes.io/name: {{ .Chart.Name }}
{{- end }}

{{/* Common labels for every resource of the chart. */}}
{{- define "erp-mock.labels" -}}
{{ include "erp-mock.selectorLabels" . }}
app.kubernetes.io/part-of: tracestock
app.kubernetes.io/version: {{ .Values.image.tag | quote }}
{{- end }}
