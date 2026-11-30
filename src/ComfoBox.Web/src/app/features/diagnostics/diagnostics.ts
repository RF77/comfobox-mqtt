import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  computed,
  inject,
  signal,
} from '@angular/core';
import { DecimalPipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { ButtonModule } from '@openng/optimus-ui/button';
import { CardModule } from '@openng/optimus-ui/card';
import { ConfirmDialogModule } from '@openng/optimus-ui/confirmdialog';
import { MessageModule } from '@openng/optimus-ui/message';
import { TableModule } from '@openng/optimus-ui/table';
import { TagModule } from '@openng/optimus-ui/tag';
import { TabsModule } from '@openng/optimus-ui/tabs';
import { ConfirmationService, MessageService } from '@openng/optimus-ui/api';

import { HealthService } from '../../core/api/health.service';
import { BacnetService } from '../../core/api/bacnet.service';
import { ServiceService } from '../../core/api/service.service';
import { toApiError } from '../../core/api/api-client';
import { I18n } from '../../core/i18n/i18n';
import { HealthStore } from '../../core/state/health.store';
import { ItemsStore } from '../../core/state/items.store';
import { LogsStore } from '../../core/state/logs.store';
import { formatDateTime, formatNumber, formatRelative, formatUptime } from '../../core/util/format';
import type { ErrorEntryDto } from '../../core/models/status.model';
import type { BacnetAnalysis } from '../../core/models/bacnet.model';
import type { ItemDto } from '../../core/models/item.model';
import { LogViewerComponent } from './logs/log-viewer';

/** Eine Zeile in einem der Werte-Blöcke. */
interface ValueRow {
  /** Die Bezeichnung in der gewählten Sprache. */
  readonly label: string;
  /** Der Wert als Text (Zahl mit Einheit oder Enum-Name). */
  readonly display: string;
  /** Der Rohwert eines Enums (die Nummer) - sonst `null`. */
  readonly raw: string | null;
  /** Der Tooltip: Katalog-Beschreibung und MQTT-Topic. */
  readonly tooltip: string;
  /** Das MQTT-Topic (oder `null`). */
  readonly topic: string | null;
}

/**
 * Die Diagnoseseite: Health-Checks, Fehlerhistorie, Schreibvorgänge,
 * Verbindungen, die Werte der Anlage und das Protokoll (Log-Viewer).
 */
@Component({
  selector: 'app-diagnostics',
  imports: [
    ButtonModule,
    CardModule,
    ConfirmDialogModule,
    DecimalPipe,
    FormsModule,
    LogViewerComponent,
    MessageModule,
    RouterLink,
    TableModule,
    TabsModule,
    TagModule,
  ],
  changeDetection: ChangeDetectionStrategy.OnPush,
  templateUrl: './diagnostics.html',
  styleUrl: './diagnostics.scss',
})
export class DiagnosticsComponent {
  /** Der Zustand des Gateways. */
  readonly health = inject(HealthStore);

  /** Der Zustand des Log-Viewers. */
  readonly logs = inject(LogsStore);

  /** Der Item-Katalog (die V2-Werte der Anlage). */
  readonly items = inject(ItemsStore);

  private readonly api = inject(HealthService);

  private readonly bacnetApi = inject(BacnetService);

  private readonly service = inject(ServiceService);

  private readonly confirm = inject(ConfirmationService);

  private readonly messages = inject(MessageService);

  /** Läuft gerade eine BACnet-Steueraktion? */
  readonly bacnetControlBusy = signal<'restart' | 'disable' | 'enable' | null>(null);

  /** Die Bezeichnung des BACnet-Zustands in der gewählten Sprache. */
  readonly bacnetStateLabel = computed(() => {
    const b = this.t().bacnet;

    switch (this.health.status()?.bacnet.state) {
      case 'disabled':
        return b.disabled;
      case 'connecting':
        return b.connecting;
      case 'online':
        return b.online;
      case 'degraded':
        return b.degraded;
      case 'backoff':
        return b.backoff;
      case 'faulted':
        return b.faulted;
      default:
        return b.unknown;
    }
  });

  /** Die Farbe des BACnet-Zustands. */
  readonly bacnetStateSeverity = computed(() => {
    switch (this.health.status()?.bacnet.state) {
      case 'online':
        return 'success';
      case 'degraded':
        return 'warn';
      case 'connecting':
        return 'info';
      case 'disabled':
        return 'secondary';
      default:
        return 'danger';
    }
  });

  /** Der nächste Verbindungsversuch als Text (oder `null`). */
  readonly nextRetry = computed(() => {
    const bacnet = this.health.status()?.bacnet;

    if (!bacnet?.nextRetryAt) {
      return null;
    }

    const seconds = Math.max(
      0,
      Math.round((new Date(bacnet.nextRetryAt).getTime() - Date.now()) / 1000),
    );

    return this.t().bacnet.nextRetry(seconds, bacnet.retryAttempt);
  });

  /** Die Texte der Oberfläche. */
  readonly i18n = inject(I18n);

  /** Die Texte der gewählten Sprache. */
  readonly t = this.i18n.t;

  /** Die Fehlerhistorie. */
  readonly errors = signal<ErrorEntryDto[]>([]);

  /** Der aktive Tab der Diagnose-Seite. */
  readonly activeTab = signal('checks');

  /** Die Auswertung der BACnet-Bus-Analyse. */
  readonly bacnet = signal<BacnetAnalysis | null>(null);

  /** Läuft gerade eine Anfrage an die Bus-Analyse? */
  readonly bacnetBusy = signal(false);

  /** Läuft gerade eine Beobachtung? */
  readonly observing = computed(() => this.bacnet()?.observing ?? false);

  /**
   * Die Zähler der Bus-Ereignisse - nur die mit einem Wert größer null.
   *
   * <p>Die Aufbereitung liegt im Signal, nicht im Template: so bleibt der
   * Template-Block flach (kein verschachtelter {@code @for} in einem
   * {@code @if}).
   */
  readonly bacnetCounters = computed(() => {
    const analysis = this.bacnet();

    if (!analysis) {
      return [];
    }

    return Object.entries(analysis.counters)
      .filter(([, value]) => value > 0)
      .map(([kind, value]) => ({ kind, label: this.bacnetKindLabel(kind), value }));
  });

  /** Die gewünschte Beobachtungsdauer in Sekunden. */
  readonly bacnetDuration = signal(15);

  /** Soll das Polling während der Beobachtung pausiert werden? */
  readonly bacnetPausePolling = signal(true);

  /** Die verfügbaren Beobachtungsdauern. */
  readonly bacnetDurations = [5, 10, 15, 30, 60, 120];

  private bacnetTimer: ReturnType<typeof setInterval> | null = null;

  /** Der Schweregrad-Filter. */
  readonly severity = signal<string | null>(null);

  /** Die gefilterte Fehlerhistorie. */
  readonly filteredErrors = computed(() => {
    const severity = this.severity();

    if (!severity) {
      return this.errors();
    }

    return this.errors().filter((entry) => entry.severity === severity);
  });

  /** Die verfügbaren Schweregrade. */
  readonly severities = computed(() => {
    const seen = new Set<string>();

    for (const entry of this.errors()) {
      seen.add(entry.severity);
    }

    return [...seen].sort();
  });

  /** Die Health-Checks. */
  readonly checks = computed(() => this.health.health()?.checks ?? []);

  /**
   * Das MQTT-Topic der berechneten Überhitzung.
   *
   * <p>Die abgeleiteten Werte (`Status/Derived/*`) sind **keine**
   * Katalog-Items: sie stehen nicht in `/api/items`. In der Oberfläche
   * erscheinen sie deshalb nur als erklärender Hinweis, nie als Live-Wert.</p>
   */
  readonly superheatTopic = 'ComfoBox/Status/Derived/Superheat';

  /** Der Pfad der Hilfeseite „Warum bleibt ein Raum kalt?". */
  readonly heatingHelpLink = '/help/warum-bleibt-ein-raum-kalt';

  /** Die Items des Katalogs nach Id. */
  private readonly itemsById = computed(() => {
    const map = new Map<string, ItemDto>();

    for (const item of this.items.items()) {
      map.set(item.id, item);
    }

    return map;
  });

  /** Die Werte des Blocks „Warum heizt es nicht?". */
  readonly heatingRows = computed<ValueRow[]>(() => {
    const labels = this.t().diagnostics;
    const byId = this.itemsById();

    return [
      this.row(byId.get('status.zone.override'), labels.zoneOverride),
      this.row(byId.get('status.zone.state'), labels.zoneState),
      this.row(byId.get('status.zone.set_point_type'), labels.zoneSetPointType),
      this.row(byId.get('status.warm_water.state'), labels.warmWaterState),
      this.row(byId.get('status.warm_water.override'), labels.warmWaterOverride),
      this.row(byId.get('status.heat_pump.return_temperature'), labels.heatPumpReturnTemperature),
      this.row(byId.get('status.zone.flow_temperature'), labels.zoneFlowTemperature),
    ].filter((row): row is ValueRow => row !== null);
  });

  /** Die Werte des Blocks „Kältekreis". */
  readonly refrigerantRows = computed<ValueRow[]>(() => {
    const labels = this.t().diagnostics;
    const byId = this.itemsById();

    return [
      this.row(byId.get('status.heat_pump.suction_gas_temperature'), labels.suctionGasTemperature),
      this.row(byId.get('status.heat_pump.hot_gas_temperature'), labels.hotGasTemperature),
      this.row(byId.get('status.heat_pump.evaporator_temperature'), labels.evaporatorTemperature),
      this.row(byId.get('status.heat_pump.condenser_temperature'), labels.condenserTemperature),
      this.row(byId.get('status.heat_pump.defrost_delta_actual'), labels.defrostDeltaActual),
    ].filter((row): row is ValueRow => row !== null);
  });

  /** Sind die Werte der Anlage schon geladen? */
  readonly valuesLoading = computed(() => this.items.count() === 0 && !this.items.error());

  constructor() {
    void this.load();
    void this.logs.load();
    void this.loadBacnet();

    // Die Shell lädt den Katalog beim Start. Wird die Seite direkt
    // aufgerufen (Neuladen im Browser), ist er unter Umständen noch leer.
    if (this.items.count() === 0) {
      void this.items.load();
    }

    // Der Aktualisierungs-Timer darf die Seite nicht überleben.
    inject(DestroyRef).onDestroy(() => {
      if (this.bacnetTimer !== null) {
        clearInterval(this.bacnetTimer);
        this.bacnetTimer = null;
      }
    });
  }

  /**
   * Lädt die Auswertung der BACnet-Bus-Analyse.
   *
   * <p>Während einer laufenden Beobachtung wird der Wert regelmäßig
   * nachgeladen - so sieht der Nutzer den Token-Umlauf live.
   */
  async loadBacnet(): Promise<void> {
    try {
      const analysis = await this.bacnetApi.getAnalysis();
      this.bacnet.set(analysis);

      this.updateBacnetTimer(analysis.observing);
    } catch {
      // Die Analyse ist optional - ein Fehler darf die Seite nicht brechen.
    }
  }

  /**
   * Startet eine neue Beobachtung.
   */
  async startBacnetObservation(): Promise<void> {
    this.bacnetBusy.set(true);

    try {
      const analysis = await this.bacnetApi.startObservation({
        durationSeconds: this.bacnetDuration(),
        pausePolling: this.bacnetPausePolling(),
      });

      this.bacnet.set(analysis);
      this.updateBacnetTimer(true);
    } catch {
      // Der Fehler wird unten angezeigt.
    } finally {
      this.bacnetBusy.set(false);
    }
  }

  /**
   * Beendet die Beobachtung - das Polling läuft wieder an.
   */
  async stopBacnetObservation(): Promise<void> {
    this.bacnetBusy.set(true);

    try {
      const analysis = await this.bacnetApi.stopObservation();
      this.bacnet.set(analysis);
      this.updateBacnetTimer(false);
    } catch {
      // Der Fehler wird unten angezeigt.
    } finally {
      this.bacnetBusy.set(false);
    }
  }

  /**
   * Baut den BACnet-Port neu auf.
   */
  async restartBacnet(): Promise<void> {
    await this.runBacnetControl('restart', () => this.service.restartBacnet(), this.t().bacnet.restartDone);
  }

  /**
   * Setzt BACnet aus (mit Bestätigung).
   */
  disableBacnet(): void {
    const texts = this.t().bacnet;

    this.confirm.confirm({
      header: texts.disableTitle,
      message: texts.disableText,
      icon: 'pi pi-exclamation-triangle',
      acceptLabel: texts.disableAccept,
      rejectLabel: this.t().common.cancel,
      acceptButtonStyleClass: 'p-button-danger',
      accept: () => void this.runBacnetControl('disable', () => this.service.disableBacnet(), texts.disableDone),
    });
  }

  /**
   * Schaltet BACnet wieder ein.
   */
  async enableBacnet(): Promise<void> {
    await this.runBacnetControl('enable', () => this.service.enableBacnet(), this.t().bacnet.enableDone);
  }

  /**
   * Führt eine BACnet-Steueraktion aus und lädt den Status neu.
   *
   * <p>Nach der Aktion wird der Status neu geladen - der Zustand hat sich
   * serverseitig geändert, die Seite soll ihn sofort zeigen.</p>
   */
  private async runBacnetControl(
    action: 'restart' | 'disable' | 'enable',
    invoke: () => Promise<void>,
    success: string,
  ): Promise<void> {
    this.bacnetControlBusy.set(action);

    try {
      await invoke();
      this.messages.add({ severity: 'success', summary: success, life: 6000 });
      await this.health.load();
    } catch (error) {
      const apiError = toApiError(error);
      this.messages.add({
        severity: 'error',
        summary: apiError.code,
        detail: apiError.message,
        life: 8000,
      });
    } finally {
      this.bacnetControlBusy.set(null);
    }
  }

  /**
   * Startet oder stoppt den Aktualisierungs-Timer.
   *
   * @param active Läuft eine Beobachtung?
   */
  private updateBacnetTimer(active: boolean): void {
    if (this.bacnetTimer !== null) {
      clearInterval(this.bacnetTimer);
      this.bacnetTimer = null;
    }

    if (!active) {
      return;
    }

    this.bacnetTimer = setInterval(() => void this.loadBacnet(), 2000);
  }

  /**
   * Die Bezeichnung einer Ereignisart.
   *
   * @param kind Die Ereignisart (englischer Name aus dem Gateway).
   * @returns Die Bezeichnung in der gewählten Sprache.
   */
  bacnetKindLabel(kind: string): string {
    const k = this.t().diagnostics;

    switch (kind) {
      case 'TokenReceived':
        return k.kindTokenReceived;
      case 'TokenUsed':
        return k.kindTokenUsed;
      case 'TokenPassed':
        return k.kindTokenPassed;
      case 'PollForMaster':
        return k.kindPollForMaster;
      case 'SoleMaster':
        return k.kindSoleMaster;
      case 'FrameReceived':
        return k.kindFrameReceived;
      case 'FrameSent':
        return k.kindFrameSent;
      case 'DataReceived':
        return k.kindDataReceived;
      case 'ReplyPosted':
        return k.kindReplyPosted;
      default:
        return kind;
    }
  }

  /**
   * Baut eine Zeile für einen Werte-Block.
   *
   * @param item Das Item (oder `undefined`, wenn der Katalog es nicht kennt).
   * @param label Die Bezeichnung in der gewählten Sprache.
   * @returns Die Zeile - oder `null`, wenn das Item fehlt.
   */
  private row(item: ItemDto | undefined, label: string): ValueRow | null {
    if (!item) {
      return null;
    }

    return {
      label,
      display: this.valueText(item),
      raw: item.kind === 'enum' && item.value !== null ? String(item.value) : null,
      tooltip: this.tooltipText(item),
      topic: item.stateTopic,
    };
  }

  /** Der Anzeigetext eines Items: Zahl mit Einheit oder Enum-Name. */
  private valueText(item: ItemDto): string {
    if (item.kind === 'enum') {
      return item.valueText ?? this.t().common.dash;
    }

    if (item.value === null) {
      return this.t().common.dash;
    }

    const number = formatNumber(item.value);

    return item.unit ? `${number} ${item.unit}` : number;
  }

  /**
   * Der Tooltip eines Items.
   *
   * <p>Basis ist die Katalog-Beschreibung; liefert das Gateway sie nicht
   * (derzeit der Fall), steht dort der Anzeigename. Das MQTT-Topic kommt in
   * die zweite Zeile.</p>
   */
  private tooltipText(item: ItemDto): string {
    const description = item.description ?? item.displayName;

    return item.stateTopic ? `${description}\n${item.stateTopic}` : description;
  }

  /** Lädt die Diagnose-Daten. */
  async load(): Promise<void> {
    await this.health.load();

    try {
      this.errors.set(await this.api.getErrors());
    } catch {
      this.errors.set([]);
    }
  }

  /** Die Severity eines Fehlers (für die Farbe). */
  severityClass(value: string): string {
    switch (value) {
      case 'error':
        return 'cb-severity-error';
      case 'warning':
        return 'cb-severity-warning';
      default:
        return 'cb-severity-info';
    }
  }

  /** Die Klasse des Health-Checks. */
  stateClass(value: string): string {    switch (value) {
      case 'online':
        return 'cb-state-online';
      case 'degraded':
        return 'cb-state-degraded';
      default:
        return 'cb-state-offline';
    }
  }

  /** Formatiert einen Zeitstempel. */
  formatDate(value: string | null | undefined): string {
    return formatDateTime(value);
  }

  /** Formatiert einen Zeitstempel (relativ). */
  formatRelative(value: string | null | undefined): string {
    return formatRelative(value);
  }

  /** Formatiert eine Laufzeit. */
  formatUptime(seconds: number | null | undefined): string {
    return formatUptime(seconds);
  }
}
