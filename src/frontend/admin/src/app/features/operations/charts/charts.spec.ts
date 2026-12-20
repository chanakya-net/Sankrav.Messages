import { TestBed } from '@angular/core/testing';
import { Chart } from 'chart.js';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { emptyTotals, type Allocation } from '../models';
import { BudgetChart } from './budget-chart';
import { DailyActivityChart } from './daily-activity-chart';
import { dailyDeliveryRate, ratePercent } from './daily-activity-chart.config';
import { OverviewCharts } from './overview-charts';

const allocation: Allocation = {
  id: 'dec', app: 'retail', start: '2026-12-01', end: '2026-12-31', limit: '1000', available: '600',
  settled: '350', held: '50', version: 1, paused: false, freeze: null, threshold: 0, renewal: '1000',
};

const contexts = new WeakMap<HTMLCanvasElement, CanvasRenderingContext2D>();

function stubContext(canvas: HTMLCanvasElement): CanvasRenderingContext2D {
  const existing = contexts.get(canvas);
  if (existing) return existing;
  const noop = () => undefined;
  const target: Record<string, unknown> = {
    canvas,
    length: undefined,
    measureText: () => ({ width: 20, actualBoundingBoxAscent: 8, actualBoundingBoxDescent: 2 }),
    getLineDash: () => [],
    createLinearGradient: () => ({ addColorStop: noop }),
  };
  const proxy = new Proxy(target, {
    get: (obj, prop) => (typeof prop === 'string' && prop in obj ? obj[prop] : noop),
  }) as unknown as CanvasRenderingContext2D;
  contexts.set(canvas, proxy);
  return proxy;
}

function attach(fixture: { nativeElement: HTMLElement; destroy: () => void }): () => void {
  document.body.appendChild(fixture.nativeElement);
  return () => {
    fixture.destroy();
    fixture.nativeElement.remove();
  };
}

class MockResizeObserver {
  observe(): void { /* noop */ }
  unobserve(): void { /* noop */ }
  disconnect(): void { /* noop */ }
}

function setupChartEnv(): void {
  vi.stubGlobal('ResizeObserver', MockResizeObserver);
  vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockImplementation(function (this: HTMLCanvasElement) {
    return stubContext(this);
  });
}

function teardownChartEnv(): void {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
}

describe('overview charts lifecycle', () => {
  beforeEach(setupChartEnv);
  afterEach(teardownChartEnv);

  it('exercises Chart.js lifecycle, event-basis mode suppression, pipeline summaries, and lazy tables', () => {
    const updateSpy = vi.spyOn(Chart.prototype, 'update');
    const destroySpy = vi.spyOn(Chart.prototype, 'destroy');
    const fixture = TestBed.createComponent(OverviewCharts);
    const cleanup = attach(fixture);
    fixture.componentRef.setInput('products', [{ applicationId: 'retail', stats: emptyTotals(), balance: allocation }]);
    fixture.detectChanges();
    expect(fixture.componentInstance.hasActivity()).toBe(false);
    expect(fixture.componentInstance.hasBudgets()).toBe(true);

    fixture.componentRef.setInput('products', [{
      applicationId: 'retail',
      stats: { ...emptyTotals(), requested: 1, delivered: 7, read: 9 },
      balance: allocation,
    }]);
    fixture.componentRef.setInput('eventBasis', true);
    fixture.componentInstance.outcomeMode.set('funnel');
    fixture.detectChanges();
    expect(fixture.componentInstance.hasActivity()).toBe(true);
    expect(fixture.componentInstance.effectiveMode()).toBe('products');

    fixture.componentRef.setInput('eventBasis', false);
    fixture.componentInstance.outcomesTableOpen.set(true);
    fixture.detectChanges();
    expect(fixture.componentInstance.effectiveMode()).toBe('funnel');
    expect(fixture.componentInstance.outcomesSummary()).toContain('Delivery pipeline stages');
    expect(fixture.nativeElement.textContent).toContain('Accepted');
    expect(updateSpy).toHaveBeenCalled();

    cleanup();
    expect(destroySpy).toHaveBeenCalled();
  });
});

describe('daily activity and budget charts', () => {
  beforeEach(setupChartEnv);
  afterEach(teardownChartEnv);

  it('suppresses invalid/multi-attempt rates, skips identical redraws, and destroys Chart instances', () => {
    expect(ratePercent(0, 0)).toBeNull();
    expect(ratePercent(2, 1)).toBeNull();
    expect(ratePercent(0, 10)).toBe(0);
    expect(ratePercent(8, 10)).toBe(80);
    expect(dailyDeliveryRate({
      ...emptyTotals(), day: '2026-12-01', requested: 1, accepted: 2, sent: 2, delivered: 2, read: 2, retries: 1,
    })).toBeNull();

    const updateSpy = vi.spyOn(Chart.prototype, 'update');
    const destroySpy = vi.spyOn(Chart.prototype, 'destroy');
    const fixture = TestBed.createComponent(DailyActivityChart);
    const cleanup = attach(fixture);
    const days = [
      { ...emptyTotals(), day: '2026-12-01', requested: 10, delivered: 8, read: 4 },
      { ...emptyTotals(), day: '2026-12-02', requested: 0, delivered: 0, read: 0 },
    ];
    fixture.componentRef.setInput('days', days);
    fixture.detectChanges();
    const afterMount = updateSpy.mock.calls.length;

    fixture.componentRef.setInput('days', structuredClone(days));
    fixture.detectChanges();
    expect(updateSpy.mock.calls.length).toBe(afterMount);

    fixture.componentInstance.mode.set('rate');
    fixture.componentInstance.tableOpen.set(true);
    fixture.detectChanges();
    expect(fixture.componentInstance.chartSummary()).toContain('delivery 80%');
    expect(fixture.nativeElement.textContent).toContain('—');

    fixture.componentRef.setInput('days', [
      { ...emptyTotals(), day: '2026-12-01', requested: 1, accepted: 2, sent: 2, delivered: 2, read: 2, retries: 1 },
    ]);
    fixture.detectChanges();
    expect(fixture.componentInstance.chartSummary()).toContain('unavailable (multiple attempts)');
    expect(fixture.nativeElement.textContent).not.toContain('200%');

    fixture.componentRef.setInput('eventBasis', true);
    fixture.detectChanges();
    expect(fixture.componentInstance.effectiveMode()).toBe('volume');
    expect(fixture.componentInstance.chartSummary()).toContain('Event-date activity');

    cleanup();
    expect(destroySpy).toHaveBeenCalled();
  });

  it('handles zero-limit and funded doughnut updates with Chart.js cleanup', () => {
    const destroySpy = vi.spyOn(Chart.prototype, 'destroy');
    const fixture = TestBed.createComponent(BudgetChart);
    const cleanup = attach(fixture);
    fixture.componentRef.setInput('allocation', { ...allocation, limit: '0', settled: '0', held: '0', available: '0' });
    fixture.detectChanges();
    expect(fixture.componentInstance.hasLimit()).toBe(false);
    fixture.componentRef.setInput('allocation', allocation);
    fixture.detectChanges();
    expect(fixture.componentInstance.hasLimit()).toBe(true);
    expect(fixture.componentInstance.chartSummary()).toContain('Settled ₹350.000');
    cleanup();
    expect(destroySpy).toHaveBeenCalled();
  });
});
