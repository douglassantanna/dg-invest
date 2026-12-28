import { HttpContext, HttpContextToken, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { catchError, finalize } from 'rxjs';
import { LoadingService } from '../services/loading.service';

export const SKIP_LOADING_OVERLAY = new HttpContextToken<boolean>(() => false);

export function silentHttpContext(): HttpContext {
  return new HttpContext().set(SKIP_LOADING_OVERLAY, true);
}

export const loadingInterceptor: HttpInterceptorFn = (req, next) => {
  if (req.context.get(SKIP_LOADING_OVERLAY)) {
    return next(req);
  }

  const loadingService = inject(LoadingService);
  loadingService.show();
  return next(req)
    .pipe(
      finalize(() => { loadingService.hide(); }),
      catchError((error) => {
        loadingService.hide();
        throw error;
      })
    );
};
