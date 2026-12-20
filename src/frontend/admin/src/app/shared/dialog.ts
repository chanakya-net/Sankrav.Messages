import { type DestroyRef, Injectable, signal } from '@angular/core';

interface Question {
  title: string;
  description: string;
  choices: string[];
  resolve: (answer: number) => void;
}

@Injectable({ providedIn: 'root' })
export class Dialog {
  readonly question = signal<Question | null>(null);

  ask(title: string, description: string, choices: string[], owner?: DestroyRef): Promise<number> {
    if (owner?.destroyed) return Promise.resolve(0);
    this.close();
    return new Promise(resolve => {
      const question: Question = {
        title, description, choices,
        resolve: answer => {
          unregister?.();
          resolve(answer);
        },
      };
      const unregister = owner?.onDestroy(() => {
        if (this.question() === question) this.close();
      });
      this.question.set(question);
    });
  }

  close(answer = 0): void {
    this.question()?.resolve(answer);
    this.question.set(null);
  }
}
