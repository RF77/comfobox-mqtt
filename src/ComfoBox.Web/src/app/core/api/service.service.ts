import { inject, Injectable } from '@angular/core';

import { ApiClient } from './api-client';

/** Der Zugriff auf die Betriebssteuerung (Neustart, Reconnects). */
@Injectable({ providedIn: 'root' })
export class ServiceService {
  private readonly api = inject(ApiClient);

  /**
   * Startet den Gateway neu.
   *
   * <p>Der Neustart läuft **in-process**: der Host beendet sich kontrolliert,
   * der Supervisor startet ihn neu.
   */
  async restart(): Promise<void> {
    await this.api.post('/service/restart');
  }

  /** Verbindet die BACnet-Schnittstelle neu. */
  async reconnectBacnet(): Promise<void> {
    await this.api.post('/service/reconnect/bacnet');
  }

  /**
   * Baut den BACnet-Port neu auf (Port zu, Probe, Backoff 0).
   *
   * <p>Anders als ein bloßes `WhoIs` repariert das eine hängende
   * Reconnect-Schleife.</p>
   */
  async restartBacnet(): Promise<void> {
    await this.api.post('/service/bacnet/restart');
  }

  /**
   * Setzt BACnet aus (Wartung).
   *
   * <p>Der Port wird geschlossen, es wird nicht gepollt, und es verlässt kein
   * Frame den Prozess. Der Zustand überlebt einen Neustart.</p>
   */
  async disableBacnet(): Promise<void> {
    await this.api.post('/service/bacnet/disable');
  }

  /** Schaltet BACnet wieder ein (sofortiger Verbindungsaufbau). */
  async enableBacnet(): Promise<void> {
    await this.api.post('/service/bacnet/enable');
  }

  /** Verbindet die MQTT-Broker neu. */
  async reconnectMqtt(): Promise<void> {
    await this.api.post('/service/reconnect/mqtt');
  }
}
