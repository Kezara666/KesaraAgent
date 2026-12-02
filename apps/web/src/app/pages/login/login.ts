import { Component, inject, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { AgentApi } from '../../core/api';
import { AuthStore } from '../../core/auth';

@Component({
  selector: 'app-login',
  imports: [FormsModule],
  template: `
    <section class="panel narrow">
      <h1>Sign in</h1>
      <p class="muted">Use your Kesara Agent username and password.</p>
      <form (ngSubmit)="submit()">
        <label for="username">Username</label>
        <input id="username" name="username" autocomplete="username" [(ngModel)]="username" required />
        <label for="password">Password</label>
        <input id="password" name="password" type="password" autocomplete="current-password" [(ngModel)]="password" required />
        <button type="submit" [disabled]="busy() || username.trim().length === 0 || password.length === 0">
          {{ busy() ? 'Signing in…' : 'Sign in' }}
        </button>
      </form>
      @if (error()) {
        <p class="error" role="alert">{{ error() }}</p>
      }
    </section>
  `,
})
export class LoginComponent {
  private readonly api = inject(AgentApi);
  private readonly auth = inject(AuthStore);
  private readonly router = inject(Router);

  username = '';
  password = '';
  readonly busy = signal(false);
  readonly error = signal<string | null>(null);

  submit(): void {
    this.busy.set(true);
    this.error.set(null);
    this.api.login(this.username.trim(), this.password).subscribe({
      next: (result) => {
        this.auth.signIn(result.token);
        this.password = '';
        this.busy.set(false);
        this.router.navigateByUrl('/tasks');
      },
      error: (err) => {
        this.password = '';
        this.busy.set(false);
        this.error.set(loginMessage(err));
      },
    });
  }
}

function loginMessage(err: unknown): string {
  if (err instanceof HttpErrorResponse) {
    if (err.status === 401) return 'Wrong username or password.';
    if (err.status === 429) return 'Too many failed attempts. Wait a few minutes, then try again.';
    if (err.status === 503) return 'Login is not set up on the server yet.';
    if (err.status === 0) return 'The agent API cannot be reached.';
  }
  return 'Sign-in failed. Try again.';
}
